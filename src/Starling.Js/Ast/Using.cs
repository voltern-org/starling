// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Intrinsics;
using Starling.Js.Lex;

namespace Starling.Js.Ast;

/// <summary>The callee of a call that the <c>using</c> desugar makes to a
/// dispose operation. Only the parser creates it, so source text can not name,
/// shadow or observe the operation.</summary>
internal sealed record DisposeOperation(DisposeOp Op, JsPosition Start, JsPosition End)
    : Expression(Start, End);
