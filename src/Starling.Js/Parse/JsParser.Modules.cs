using Starling.Js.Ast;
using Starling.Js.Lex;

namespace Starling.Js.Parse;

/// <summary>
/// ES2024 §16.2 module item parsing. These productions are only dispatched by
/// <see cref="ParseProgram()"/> so static import/export declarations remain
/// restricted to program scope.
/// </summary>
public ref partial struct JsParser
{
    private Statement ParseProgramStatement()
    {
        // wp:M3-03c — `import(` / `import.` start a dynamic-import call or
        // `import.meta` *expression statement*, not a static ImportDeclaration.
        // Disambiguate on the token after `import` so static `import …` decls
        // stay routed here while the expression forms fall through to
        // ParseStatement → ParseExpression → ParsePrimary.
        if (_current.Kind == JsTokenKind.Import)
        {
            var next = _lex.Peek().Kind;
            if (next is JsTokenKind.LParen or JsTokenKind.Dot)
            {
                return ParseStatement();
            }

            // §16.1 Script : ScriptBody — an ImportDeclaration only matches the
            // Module goal; in a classic Script (and in eval code, which parses
            // with the Script goal) it is a SyntaxError at parse time.
            if (!_module)
            {
                throw new JsParseException("'import' declarations may only appear at top level of a module", _current.Start);
            }

            return ParseImportDeclaration();
        }

        if (_current.Kind == JsTokenKind.Export)
        {
            // §16.1 — ExportDeclaration likewise only matches the Module goal.
            if (!_module)
            {
                throw new JsParseException("'export' declarations may only appear at top level of a module", _current.Start);
            }

            return ParseExportDeclaration();
        }

        return ParseStatement();
    }

    /// <summary>wp:M3-03c — parse the expression-context forms of <c>import</c>:
    /// <c>import(specifier [, options])</c> (ES2024 §13.3.10 ImportCall) and
    /// <c>import.meta</c> (§13.3.12 ImportMeta). The leading <c>import</c> token
    /// is current on entry. Static <c>import …</c> declarations never reach here —
    /// they are dispatched only at program scope by
    /// <see cref="ParseProgramStatement"/>.</summary>
    private Expression ParseImportExpression()
    {
        var start = _current.Start;
        RejectEscapedKeyword(_current);
        Advance(); // import

        if (Check(JsTokenKind.Dot))
        {
            Advance(); // .
            var meta = ExpectIdentifierName("expected 'meta' after 'import.'");
            // import.source(…) and import.defer(…): the phase name must be
            // followed by an argument list, and may not contain an escape.
            if ((meta.TextEquals("source") || meta.TextEquals("defer")) && !meta.ContainsEscape
                && Check(JsTokenKind.LParen))
            {
                return ParseImportCallArguments(start, meta.TextEquals("source") ? ImportPhase.Source : ImportPhase.Defer);
            }

            if (!meta.TextEquals("meta"))
            {
                throw new JsParseException(
                    $"the only valid meta-property for import is 'import.meta' (got 'import.{meta.Lexeme}')",
                    meta.Start);
            }

            // §13.3.12 — import.meta exists only in Module goal code, and
            // neither token of a meta-property tolerates escape sequences
            // (`im\u0070ort.meta` / `import.m\u0065ta` are SyntaxErrors).
            if (!_module)
            {
                throw new JsParseException("import.meta is only valid in module code", start);
            }

            if (meta.ContainsEscape)
            {
                throw new JsParseException("'meta' of import.meta must not contain escape sequences", meta.Start);
            }

            return new ImportMetaExpression(start, meta.End);
        }

        if (Check(JsTokenKind.LParen))
        {
            return ParseImportCallArguments(start, ImportPhase.Evaluation);
        }

        throw new JsParseException(
            "'import' is only valid as 'import(...)' or 'import.meta' in expression position",
            _current.Start);
    }

    /// <summary>Parse <c>( AssignmentExpression [, AssignmentExpression] [,] )</c>
    /// of an ImportCall. The specifier is required and may not be a spread.</summary>
    private ImportCallExpression ParseImportCallArguments(JsPosition start, ImportPhase phase)
    {
        Expect(JsTokenKind.LParen, "expected '(' after import");
        // The arguments are [+In] even inside a `for` header.
        var savedNoIn = _disallowInDepth;
        _disallowInDepth = 0;
        try
        {
            var specifier = ParseAssignment();
            Expression? options = null;
            if (Match(JsTokenKind.Comma) && !Check(JsTokenKind.RParen))
            {
                options = ParseAssignment();
                Match(JsTokenKind.Comma);
            }

            var end = _current.End;
            Expect(JsTokenKind.RParen, "expected ')' to close dynamic import call");
            return new ImportCallExpression(specifier, options, start, end) { Phase = phase };
        }
        finally { _disallowInDepth = savedNoIn; }
    }

    /// <summary>Parse ES2024 §16.2.2 ImportDeclaration, with the source and
    /// defer phases (<c>import source x from</c>, <c>import defer * as ns from</c>)
    /// and a <c>with { … }</c> attributes clause.</summary>
    private ImportDeclaration ParseImportDeclaration()
    {
        var start = _current.Start;
        Advance(); // import

        if (Check(JsTokenKind.StringLiteral))
        {
            var (source, sourceEnd) = ParseModuleSpecifierString();
            var sideEffectAttributes = ParseWithClause();
            ConsumeSemicolonOrAsi();
            return new ImportDeclaration(
                new ImportSpecifier[] { new ImportSideEffectSpecifier(start, sourceEnd) },
                source, start, sourceEnd)
            {
                Attributes = sideEffectAttributes,
                Phase = ImportPhase.Evaluation,
            };
        }

        var specifiers = new List<ImportSpecifier>();
        var phase = ImportPhase.Evaluation;
        Identifier? defaultLocal = null;
        if (Check(JsTokenKind.Identifier) && !_current.ContainsEscape && _current.TextEquals("defer")
            && _lex.Peek().Kind == JsTokenKind.Star)
        {
            // import defer * as ns from "m"
            Advance(); // defer
            phase = ImportPhase.Defer;
            specifiers.Add(ParseImportNamespaceSpecifier());
        }
        else if (Check(JsTokenKind.Identifier) && !_current.ContainsEscape && _current.TextEquals("source")
            && _lex.Peek().Kind == JsTokenKind.Identifier)
        {
            // `import source x from "m"` is a source phase import, but
            // `import source from "m"` imports the default export as `source`.
            // Only `import source from from "m"` needs the token after `from`.
            var sourceTok = Advance();
            if (Check(JsTokenKind.Identifier) && _current.TextEquals("from") && !_current.ContainsEscape
                && _lex.Peek().Kind != JsTokenKind.Identifier)
            {
                CheckModuleBindingName(sourceTok);
                defaultLocal = new Identifier(sourceTok.Lexeme, sourceTok.Start, sourceTok.End);
            }
            else
            {
                phase = ImportPhase.Source;
                var local = ParseImportedBinding("expected source import binding name");
                specifiers.Add(new ImportDefaultSpecifier(local, local.Start, local.End));
            }
        }

        // The phase forms take exactly one binding, parsed above.
        if (phase == ImportPhase.Evaluation)
        {
            if (defaultLocal is not null || Check(JsTokenKind.Identifier))
            {
                var local = defaultLocal ?? ParseImportedBinding("expected default import binding name");
                specifiers.Add(new ImportDefaultSpecifier(local, local.Start, local.End));
                if (Match(JsTokenKind.Comma))
                {
                    if (Check(JsTokenKind.Star))
                    {
                        specifiers.Add(ParseImportNamespaceSpecifier());
                    }
                    else if (Check(JsTokenKind.LBrace))
                    {
                        specifiers.AddRange(ParseNamedImportSpecifiers());
                    }
                    else
                    {
                        throw new JsParseException("expected namespace or named import after ','", _current.Start);
                    }
                }
            }
            else if (Check(JsTokenKind.Star))
            {
                specifiers.Add(ParseImportNamespaceSpecifier());
            }
            else if (Check(JsTokenKind.LBrace))
            {
                specifiers.AddRange(ParseNamedImportSpecifiers());
            }
            else
            {
                throw new JsParseException("expected import binding, namespace import, named import, or string literal", _current.Start);
            }
        }

        ExpectContextualIdentifier("from", "expected 'from' in import declaration");
        var (module, end) = ParseModuleSpecifierString();
        var attributes = ParseWithClause();
        ConsumeSemicolonOrAsi();
        return new ImportDeclaration(specifiers, module, start, end) { Attributes = attributes, Phase = phase };
    }

    /// <summary>Parse an optional <c>with { key: "value", … }</c> clause. Returns
    /// an empty list when there is no clause. A repeated key is an early
    /// SyntaxError.</summary>
    private List<ImportAttribute> ParseWithClause()
    {
        if (!Check(JsTokenKind.With))
        {
            return [];
        }

        RejectEscapedKeyword(_current);
        Advance();

        Expect(JsTokenKind.LBrace, "expected '{' after 'with'");
        var attributes = new List<ImportAttribute>();
        while (!Check(JsTokenKind.RBrace))
        {
            var keyStart = _current.Start;
            var key = Check(JsTokenKind.StringLiteral)
                ? (string)Advance().Value!
                : ExpectIdentifierName("expected import attribute key").Lexeme;
            Expect(JsTokenKind.Colon, "expected ':' after import attribute key");
            var value = (string)Expect(JsTokenKind.StringLiteral, "import attribute value must be a string").Value!;
            foreach (var a in attributes)
            {
                if (a.Key == key)
                {
                    throw new JsParseException($"duplicate import attribute '{key}'", keyStart);
                }
            }

            attributes.Add(new ImportAttribute(key, value));
            if (!Match(JsTokenKind.Comma))
            {
                break;
            }
        }

        Expect(JsTokenKind.RBrace, "expected '}' to close import attributes");
        return attributes;
    }

    private ImportNamespaceSpecifier ParseImportNamespaceSpecifier()
    {
        var start = _current.Start;
        Advance(); // *
        ExpectContextualIdentifier("as", "expected 'as' in namespace import");
        var local = ParseImportedBinding("expected namespace import binding name");
        return new ImportNamespaceSpecifier(local, start, local.End);
    }

    private List<ImportSpecifier> ParseNamedImportSpecifiers()
    {
        Expect(JsTokenKind.LBrace, "expected '{' to open named import list");
        var specifiers = new List<ImportSpecifier>();
        while (!Check(JsTokenKind.RBrace))
        {
            var imported = ParseModuleExportName("expected imported name");
            Identifier local;
            if (MatchContextualIdentifier("as"))
            {
                local = ParseImportedBinding("expected local binding name after 'as'");
            }
            else if (imported is Identifier id)
            {
                // `import { x }` binds local `x` — its BindingIdentifier must
                // satisfy the strict (module) binding-name rules just like the
                // `as`-target above (so `import { eval }` / `import { await }`
                // are early errors).
                CheckBindingIdentifier(id.Name, id.Start);
                local = new Identifier(id.Name, id.Start, id.End);
            }
            else
            {
                throw new JsParseException("string-named imports require an 'as' binding", imported.Start);
            }
            specifiers.Add(new ImportNamedSpecifier(imported, local, imported.Start, local.End));
            if (!Match(JsTokenKind.Comma))
            {
                break;
            }

            if (Check(JsTokenKind.RBrace))
            {
                break;
            }
        }
        Expect(JsTokenKind.RBrace, "expected '}' to close named import list");
        return specifiers;
    }

    /// <summary>Parse ES2024 §16.2.3 ExportDeclaration.</summary>
    private ExportDeclaration ParseExportDeclaration()
    {
        var start = _current.Start;
        Advance(); // export

        // §16.2.3 — the `default` keyword may not contain a UnicodeEscapeSequence
        // (`export default …` is a SyntaxError). The lexer keeps the keyword
        // kind but tags the escape.
        if (Check(JsTokenKind.Default) && _current.ContainsEscape)
        {
            throw new JsParseException(
                "the 'default' keyword may not contain an escape sequence", _current.Start);
        }

        if (Match(JsTokenKind.Default))
        {
            return ParseExportDefaultDeclaration(start);
        }

        if (Check(JsTokenKind.Star))
        {
            return ParseExportAllDeclaration(start);
        }

        if (Check(JsTokenKind.LBrace))
        {
            return ParseExportNamedDeclaration(start);
        }

        Statement declaration = _current.Kind switch
        {
            JsTokenKind.Var => ParseVar("var"),
            JsTokenKind.Const => ParseVar("const"),
            JsTokenKind.Function => ParseFunctionDeclaration(),
            JsTokenKind.Class => ParseClassDeclarationWithExtendsTracking(),
            _ when _current.Kind == JsTokenKind.Identifier && _current.TextEquals("let") && IsLetDeclarationStart()
                => ParseVar("let"),
            _ when _current.Kind == JsTokenKind.Identifier && _current.TextEquals("async") && !_current.ContainsEscape
                && _lex.Peek().Kind == JsTokenKind.Function
                => ParseAsyncFunctionDeclaration(),
            _ => throw new JsParseException("expected declaration, 'default', '*', or named export list after 'export'", _current.Start),
        };
        return new ExportLocalDeclaration(declaration, start, declaration.End);
    }

    private FunctionDeclaration ParseAsyncFunctionDeclaration()
    {
        var asyncStart = _current.Start;
        Advance(); // async
        return ParseFunctionDeclaration(asyncStart, isAsync: true);
    }

    private ExportDefaultDeclaration ParseExportDefaultDeclaration(JsPosition start)
    {
        AstNode declaration;
        if (Check(JsTokenKind.Function))
        {
            declaration = ParseFunctionExpression();
        }
        else if (Check(JsTokenKind.Class))
        {
            declaration = ParseClassExpression();
        }
        else if (_current.Kind == JsTokenKind.Identifier && _current.TextEquals("async") && !_current.ContainsEscape
            && _lex.Peek().Kind == JsTokenKind.Function)
        {
            var asyncStart = _current.Start;
            Advance(); // async
            declaration = ParseFunctionExpression(asyncStart, isAsync: true);
        }
        else
        {
            // §16.2.3.1 — `export default AssignmentExpression ;`. It is an
            // AssignmentExpression, NOT an Expression, so a top-level comma
            // sequence (`export default a, b`) is a SyntaxError.
            var expr = ParseAssignment();
            ConsumeSemicolonOrAsi();
            return new ExportDefaultDeclaration(expr, start, expr.End);
        }
        return new ExportDefaultDeclaration(declaration, start, declaration.End);
    }

    private ExportAllDeclaration ParseExportAllDeclaration(JsPosition start)
    {
        Advance(); // *
        Identifier? exportedName = null;
        if (MatchContextualIdentifier("as"))
        {
            if (Check(JsTokenKind.StringLiteral))
            {
                // §16.2.3 — `export * as "name" from …` takes a string ModuleExportName.
                var str = ParseStringModuleExportName();
                exportedName = new Identifier(str.Value, str.Start, str.End);
            }
            else
            {
                var name = ExpectIdentifierName("expected exported namespace name after 'as'");
                exportedName = new Identifier(name.Lexeme, name.Start, name.End);
            }
        }
        ExpectContextualIdentifier("from", "expected 'from' after export *");
        var (source, end) = ParseModuleSpecifierString();
        var attributes = ParseWithClause();
        ConsumeSemicolonOrAsi();
        return new ExportAllDeclaration(source, exportedName, start, end) { Attributes = attributes };
    }

    private ExportNamedDeclaration ParseExportNamedDeclaration(JsPosition start)
    {
        Expect(JsTokenKind.LBrace, "expected '{' to open named export list");
        var specifiers = new List<ExportSpecifier>();
        while (!Check(JsTokenKind.RBrace))
        {
            var local = ParseModuleExportName("expected exported local name");
            var exported = local;
            if (MatchContextualIdentifier("as"))
            {
                exported = ParseModuleExportName("expected exported name after 'as'");
            }

            specifiers.Add(new ExportSpecifier(local, exported, local.Start, exported.End));
            if (!Match(JsTokenKind.Comma))
            {
                break;
            }

            if (Check(JsTokenKind.RBrace))
            {
                break;
            }
        }
        Expect(JsTokenKind.RBrace, "expected '}' to close named export list");

        string? source = null;
        IReadOnlyList<ImportAttribute> attributes = [];
        JsPosition end = specifiers.Count > 0 ? specifiers[^1].End : _current.End;
        if (MatchContextualIdentifier("from"))
        {
            (source, end) = ParseModuleSpecifierString();
            attributes = ParseWithClause();
        }
        ConsumeSemicolonOrAsi();
        return new ExportNamedDeclaration(specifiers, source, start, end) { Attributes = attributes };
    }

    private Identifier ParseImportedBinding(string message)
    {
        var tok = Expect(JsTokenKind.Identifier, message);
        // §16.2.2 ImportedBinding is a BindingIdentifier in strict (module) code:
        // `eval`/`arguments`/reserved words (incl. `await`) are SyntaxErrors.
        CheckModuleBindingName(tok);
        return new Identifier(tok.Lexeme, tok.Start, tok.End);
    }

    private Expression ParseModuleExportName(string message)
    {
        if (Check(JsTokenKind.StringLiteral))
        {
            return ParseStringModuleExportName();
        }
        var name = ExpectIdentifierName(message);
        return new Identifier(name.Lexeme, name.Start, name.End);
    }

    /// <summary>§16.2.1.1 — a string ModuleExportName must be well-formed
    /// Unicode (no unpaired surrogate).</summary>
    private StringLiteral ParseStringModuleExportName()
    {
        var tok = Advance();
        var value = (string)tok.Value!;
        ReadOnlySpan<char> rest = value;
        while (!rest.IsEmpty)
        {
            if (System.Text.Rune.DecodeFromUtf16(rest, out _, out var consumed) != System.Buffers.OperationStatus.Done)
            {
                throw new JsParseException("module export name must not contain an unpaired surrogate", tok.Start);
            }

            rest = rest[consumed..];
        }

        return new StringLiteral(value, tok.Start, tok.End);
    }

    private (string Source, JsPosition End) ParseModuleSpecifierString()
    {
        var tok = Expect(JsTokenKind.StringLiteral, "expected module specifier string literal");
        return ((string)tok.Value!, tok.End);
    }

    private void ExpectContextualIdentifier(string lexeme, string message)
    {
        if (!MatchContextualIdentifier(lexeme))
        {
            throw new JsParseException($"{message} (got {_current.Kind} '{_current.Lexeme}')", _current.Start);
        }
    }

    private bool MatchContextualIdentifier(string lexeme)
    {
        // §16.2.2 / §16.2.3 — the contextual keywords `as` and `from` may not
        // contain a UnicodeEscapeSequence (an escaped `from` / `as` is
        // not the keyword), so reject an escaped spelling here.
        if (_current.Kind != JsTokenKind.Identifier || _current.Lexeme != lexeme
            || _current.ContainsEscape)
        {
            return false;
        }

        Advance();
        return true;
    }
}
