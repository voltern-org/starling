// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Runtime;

/// <summary>
/// A lazily flattened string concatenation (a rope node). A String
/// <see cref="JsValue"/> stores either a <see cref="string"/> or one of these.
/// Repeated <c>s += x</c> then links nodes in O(1) instead of copying the
/// whole prefix each time, and the text is built once, on first read.
/// </summary>
/// <remarks>Children are <see cref="string"/> or <see cref="JsConcatString"/>.
/// After flattening, the node keeps only the flat string so the children can
/// be collected.</remarks>
internal sealed class JsConcatString
{
    private object? _left;
    private object? _right;
    private string? _flat;

    public JsConcatString(object left, object right, int length)
    {
        _left = left;
        _right = right;
        Length = length;
    }

    public int Length { get; }

    public string Flatten() => _flat ?? FlattenSlow();

    private string FlattenSlow()
    {
        var flat = string.Create(Length, this, static (span, root) =>
        {
            // Fill right to left, walking the left spine in a loop. A left-deep
            // rope (the s += x shape) needs no stack; a right child that is
            // itself unflattened parks its left sibling on the stack.
            var pos = span.Length;
            Stack<object>? pending = null;
            object node = root;
            while (true)
            {
                while (node is JsConcatString rope && rope._flat is null)
                {
                    if (rope._right is JsConcatString { _flat: null } right)
                    {
                        (pending ??= new Stack<object>()).Push(rope._left!);
                        node = right;
                        continue;
                    }

                    var leaf = LeafText(rope._right!);
                    pos -= leaf.Length;
                    leaf.CopyTo(span[pos..]);
                    node = rope._left!;
                }

                var s = LeafText(node);
                pos -= s.Length;
                s.CopyTo(span[pos..]);
                if (pending is null || !pending.TryPop(out node!))
                {
                    break;
                }
            }
        });
        _flat = flat;
        _left = null;
        _right = null;
        return flat;
    }

    private static string LeafText(object node) => node as string ?? ((JsConcatString)node)._flat!;
}
