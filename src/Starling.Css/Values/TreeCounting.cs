// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Css.Parser;
using Starling.Dom;

namespace Starling.Css.Values;

/// <summary>
/// CSS Values 5 §10. Count DOM children before resolving lengths. Slot
/// assignment, layout and generated pseudo-elements do not change the list.
/// </summary>
internal static class TreeCounting
{
    private static readonly ConditionalWeakTable<Node, Siblings> Parents = new();

    public static bool Observed(Node parent) => Parents.TryGetValue(parent, out _);

    // Count once per parent and DOM revision, even for siblings styled in
    // parallel. Weak keys do not keep a removed child or its subtree alive.
    private sealed class Siblings
    {
        private readonly Lock _lock = new();
        private readonly ConditionalWeakTable<Element, Position> _positions = new();
        private int? _version;
        private int _count;

        public int Read(Node parent, Element element, bool index)
        {
            lock (_lock)
            {
                var version = element.OwnerDocument?.MutationVersion;
                if (version is null || _version != version || !_positions.TryGetValue(element, out var position))
                {
                    _positions.Clear();
                    _version = version;
                    _count = 0;
                    for (var child = parent.FirstElementChild; child is not null; child = child.NextElementSibling)
                    {
                        _positions.Add(child, new Position(++_count));
                    }

                    if (!_positions.TryGetValue(element, out position))
                    {
                        return 1;
                    }
                }

                return index ? position.Index : _count;
            }
        }

        private sealed record Position(int Index);
    }

    public static bool Contains(IReadOnlyList<CssComponentValue> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is CssFunction function
                && (function.Name.Equals("sibling-index", StringComparison.OrdinalIgnoreCase)
                    || function.Name.Equals("sibling-count", StringComparison.OrdinalIgnoreCase)
                    || Contains(function.Values)))
            {
                return true;
            }
            if (values[i] is CssSimpleBlock block && Contains(block.Values))
            {
                return true;
            }
        }

        return false;
    }

    // A changed instance also tells the cascade not to share this result
    // with another element that matches the same declarations.
    public static CssValue Bind(CssValue value, Element? element, bool outsideScope = false)
    {
        switch (value)
        {
            case CssCalc calc:
                var expression = Bind(calc.Expression, element, outsideScope);
                return ReferenceEquals(expression, calc.Expression) ? calc : CalcEvaluator.ToCssValue(expression);
            case CssCalcSize size:
                var basis = Bind(size.Basis, element, outsideScope);
                var calculation = Bind(size.Calculation, element, outsideScope);
                return ReferenceEquals(basis, size.Basis) && ReferenceEquals(calculation, size.Calculation)
                    ? size : new CssCalcSize(basis, calculation);
            case CssFunctionValue function:
                return Bind(function.Arguments, element, outsideScope) is { } args ? function with { Arguments = args } : function;
            case CssValueList list:
                return Bind(list.Values, element, outsideScope) is { } items ? new CssValueList(items) : list;
            default:
                return value;
        }
    }

    private static CssValue[]? Bind(IReadOnlyList<CssValue> values, Element? element, bool outsideScope)
    {
        CssValue[]? changed = null;
        for (var i = 0; i < values.Count; i++)
        {
            var item = Bind(values[i], element, outsideScope);
            if (!ReferenceEquals(item, values[i]))
            {
                (changed ??= [.. values])[i] = item;
            }
        }

        return changed;
    }

    private static CalcNode Bind(CalcNode node, Element? element, bool outsideScope)
    {
        switch (node)
        {
            case CalcFunction { Name: "sibling-index" or "sibling-count" } sibling:
                // CSSWG #13736. A failed tree-scoped reference behaves
                // like an only child, hiding the contents of a shadow tree.
                if (outsideScope || element?.ParentNode is not { } parent)
                {
                    return new CalcNumber(1);
                }

                var siblings = Parents.GetValue(parent, static _ => new Siblings());
                return new CalcNumber(siblings.Read(parent, element, sibling.Name == "sibling-index"));
            case CalcFunction function:
                CalcNode[]? changed = null;
                for (var i = 0; i < function.Arguments.Count; i++)
                {
                    var arg = Bind(function.Arguments[i], element, outsideScope);
                    if (!ReferenceEquals(arg, function.Arguments[i]))
                    {
                        (changed ??= [.. function.Arguments])[i] = arg;
                    }
                }

                return changed is null ? node : function with { Arguments = changed };
            case CalcBinary binary:
                var left = Bind(binary.Left, element, outsideScope);
                var right = Bind(binary.Right, element, outsideScope);
                return ReferenceEquals(left, binary.Left) && ReferenceEquals(right, binary.Right)
                    ? node : binary with { Left = left, Right = right };
            case CalcNegate negate:
                var operand = Bind(negate.Operand, element, outsideScope);
                return ReferenceEquals(operand, negate.Operand) ? node : new CalcNegate(operand);
            default:
                return node;
        }
    }
}
