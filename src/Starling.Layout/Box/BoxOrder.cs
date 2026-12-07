// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;

namespace Starling.Layout.Box;

internal static class BoxOrder
{
    public static IReadOnlyList<Box> OrderModified(List<Box> children, Func<Box, ComputedStyle?> styleOf)
    {
        var previous = double.NegativeInfinity;
        foreach (var child in children)
        {
            var order = OrderOf(child);
            if (order < previous)
            {
                // OrderBy is stable, so items with equal order keep tree order.
                return children.OrderBy(OrderOf).ToArray();
            }

            previous = order;
        }

        return children;

        double OrderOf(Box child)
        {
            var style = styleOf(child);
            return child.Kind != BoxKind.AnonymousBlock && !BlockLayout.IsOutOfFlow(style)
                && style?.Get(PropertyId.Order) is CssNumber order ? order.Value : 0;
        }
    }
}
