// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Ast;

namespace Starling.Js.Bytecode;

public sealed partial class JsCompiler
{
    /// <summary>The using-scope try that ends a module body. Its block is
    /// empty: the module items before it are its block, emitted at module
    /// scope so exports, hoisting and bindings stay top level.</summary>
    private TryStatement? _moduleUsingTry;

    private IReadOnlyList<Statement> _moduleUsingItems = [];

    private void EmitModuleItems(IReadOnlyList<Statement> body)
    {
        if (body is [.., TryStatement { IsUsingScope: true, Block.Body.Count: 0 } scope])
        {
            _moduleUsingTry = scope;
            _moduleUsingItems = body.Take(body.Count - 1).ToList();
            EmitStatement(scope);
            return;
        }

        foreach (var stmt in body)
        {
            EmitModuleItem(stmt);
        }
    }

    private void EmitTryBlock(TryStatement ts)
    {
        if (!ReferenceEquals(ts, _moduleUsingTry))
        {
            EmitStatement(ts.Block);
            return;
        }

        foreach (var stmt in _moduleUsingItems)
        {
            EmitModuleItem(stmt);
        }
    }
}
