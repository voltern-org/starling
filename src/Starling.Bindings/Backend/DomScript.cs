// SPDX-License-Identifier: Apache-2.0
using Starling.Common.Diagnostics;
using Starling.Css.Selectors;
using Starling.Dom;
using Starling.Js.Ast;
using Starling.Js.Bytecode;
using Starling.Js.Hosting;
using Starling.Js.Lex;
using Starling.Js.Parse;
using Starling.Js.Runtime;

namespace Starling.Bindings.Backend;

public sealed partial class StarlingScriptEngineFactory
{
    /// <summary>Runs a fresh document's sole inline classic script if no JavaScript state can escape.
    /// A false result leaves the script and document untouched for normal window execution.</summary>
    public bool TryRunDomScript(Document document, Element script, PreparedClassicScript prepared, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(prepared);
        if (prepared is not StarlingPreparedClassicScript classic || prepared.Source.Length >= BackgroundCompile.MinBackgroundLength
            || !document.IsHtml || DocumentSandboxing.ScriptingDisabled(document) || DocumentCsp.For(document) is not { IsEmpty: true }
            || script.Namespace != Element.HtmlNamespace || !TrustedTypeSinks.MatchesScriptText(script, prepared.Source)
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STARLING_DIAG_DUMP_SCRIPTS")))
        {
            return false;
        }

        ct.ThrowIfCancellationRequested();
        try
        {
            if (!UsesOnlyTree(sourceCache.ParseScript(prepared.Source), document))
            {
                return false;
            }
        }
        catch (JsParseException)
        {
            return false;
        }
        catch (DomException)
        {
            // Invalid selectors need the window's normal error reporting.
            return false;
        }

        var runtime = JsRuntime.CreateForHostExpressions();
        runtime.SourceCache = sourceCache;
        runtime.AbortToken = ct;
        DomTreeBindings.InstallTreeAccess(runtime.Realm);
        runtime.SetGlobal("document", JsValue.Object(DomWrappers.Wrap(runtime.Realm, document)));
        script.ScriptAlreadyStarted = true;
        document.CurrentScript = script.IsInShadowTree ? null : script;
        try
        {
            using var span = StarlingTelemetry.Span("js", $"run {prepared.Label} ({prepared.Source.Length} chars)");
            new JsVm(runtime).Run(classic.Compile.Take());
            return true;
        }
        finally
        {
            document.CurrentScript = null;
        }
    }

    // Admit only primitive calculations and tree reads before the final write. No earlier
    // statement can invalidate a resolved receiver, install callbacks or retain a wrapper.
    private static bool UsesOnlyTree(Program program, Document document)
    {
        if (program.Body.Count == 0 || program.Body[^1] is not ExpressionStatement
            {
                Expression: AssignmentExpression
                {
                    Op: JsTokenKind.Eq or JsTokenKind.PlusEq,
                    Target: MemberExpression { Computed: false, Optional: false, Property: Identifier { Name: "textContent" or "id" or "className" } } target,
                } assignment,
            })
        {
            return false;
        }

        for (var i = 0; i < program.Body.Count - 1; i++)
        {
            if (program.Body[i] is not ExpressionStatement statement || !Primitive(statement.Expression, document))
            {
                return false;
            }
        }

        return Lookup(target.Object, document) is { ChildElementCount: 0 } && Primitive(assignment.Value, document);
    }

    private static bool Primitive(Expression expression, Document document) => expression switch
    {
        StringLiteral or NumericLiteral or BooleanLiteral or NullLiteral => true,
        BinaryExpression binary => binary.Op is JsTokenKind.Plus or JsTokenKind.Minus or JsTokenKind.Star or JsTokenKind.Slash
            && Primitive(binary.Left, document) && Primitive(binary.Right, document),
        MemberExpression { Computed: false, Optional: false, Property: Identifier property } member =>
            property.Name is "textContent" or "id" or "className" or "localName" or "tagName" or "childElementCount"
            && Lookup(member.Object, document) is not null,
        _ => false,
    };

    private static Element? Lookup(Expression expression, Document document)
    {
        if (expression is not CallExpression
            {
                Optional: false, Arguments: [StringLiteral argument],
                Callee: MemberExpression { Object: Identifier { Name: "document" }, Computed: false, Optional: false, Property: Identifier method },
            })
        {
            return null;
        }

        var element = method.Name switch
        {
            "getElementById" => document.GetElementById(argument.Value),
            "querySelector" => document.QuerySelector(argument.Value),
            _ => null,
        };
        return element is { Namespace: Element.HtmlNamespace, LocalName: not ("script" or "style" or "form" or "select") } ? element : null;
    }
}
