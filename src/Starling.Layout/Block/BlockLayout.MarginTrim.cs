// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;

namespace Starling.Layout.Block;

internal sealed partial class BlockLayout
{
    private static (bool BlockStart, bool BlockEnd) MarginTrimOf(ComputedStyle? style)
    {
        var value = style?.Get(PropertyId.MarginTrim);
        if (value is CssKeyword keyword)
        {
            return keyword.Name switch
            {
                "block" => (true, true),
                "block-start" => (true, false),
                "block-end" => (false, true),
                _ => (false, false),
            };
        }

        if (value is CssValueList list)
        {
            var start = false;
            var end = false;
            foreach (var item in list.Values)
            {
                if (item is CssKeyword { Name: "block-start" })
                {
                    start = true;
                }
                else if (item is CssKeyword { Name: "block-end" })
                {
                    end = true;
                }
            }

            return (start, end);
        }

        return (false, false);
    }

    private static bool IsVerticalSelfCollapsing(Box.Box child, double blockExtent)
        => child is BlockBox && child.Kind != BoxKind.AnonymousBlock
            && blockExtent == 0 && child.Children.Count == 0;

    /// <summary>Discards the trailing margin group of a box whose bottom
    /// margins collapse out to a trimmed block-end edge.</summary>
    private void TrimTrailingMarginGroup(Box.Box box)
    {
        if (!box.ChildMarginsCollapseOutBottom || box.ChildMarginBottom == default)
        {
            return;
        }

        var baseY = box.Frame.Height - box.Border.Vertical - box.Padding.Vertical;
        box.ChildMarginBottom = default;
        ForgetFinalLayouts(box);
        Box.Box? lastContent = null;
        for (var i = box.Children.Count - 1; i >= 0; i--)
        {
            var child = box.Children[i];
            if (IsOutOfFlow(child.Style) || GetFloatSide(child.Style) is not null)
            {
                continue;
            }

            if (child.Kind == BoxKind.AnonymousBlock)
            {
                if (child.Frame.Height == 0)
                {
                    child.Frame = child.Frame with { Y = baseY };
                    continue;
                }

                break;
            }

            if (child.MarginsCollapseThrough && child.Frame.Height == 0)
            {
                child.Frame = child.Frame with { Y = baseY };
                continue;
            }

            lastContent = child;
            break;
        }

        if (lastContent is not null)
        {
            TrimTrailingMarginGroup(lastContent);
        }
    }
}
