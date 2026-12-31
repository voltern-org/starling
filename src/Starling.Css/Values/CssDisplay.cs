// SPDX-License-Identifier: Apache-2.0

namespace Starling.Css.Values;

/// <summary>CSS Display 3 §2. Canonical display values retain the list marker across box transformations.</summary>
public static class CssDisplay
{
    // Keep these tags in sync with css_display in display.blood.
    private enum Component : byte
    {
        Missing, Block, Inline, RunIn, Flow, FlowRoot, Table, Flex, Grid, GridLanes, Ruby, ListItem,
    }

    internal static CssKeyword? Normalize(IReadOnlyList<CssValue> values)
    {
        if (values.Count is < 1 or > 3)
        {
            return null;
        }

        Span<byte> parts = stackalloc byte[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is not CssKeyword keyword)
            {
                return null;
            }
            parts[i] = (byte)(keyword.Name switch
            {
                "block" => Component.Block,
                "inline" => Component.Inline,
                "run-in" => Component.RunIn,
                "flow" => Component.Flow,
                "flow-root" => Component.FlowRoot,
                "table" => Component.Table,
                "flex" => Component.Flex,
                "grid" => Component.Grid,
                "grid-lanes" => Component.GridLanes,
                "ruby" => Component.Ruby,
                "list-item" => Component.ListItem,
                _ => Component.Missing,
            });
        }

#if STARLING_BLOOD_ENGINE
        var result = Starling.Codecs.BloodNative.CssDisplay(parts) ?? Classify(parts);
#else
        var result = Classify(parts);
#endif
        if (result < 0)
        {
            return null;
        }

        var outside = (Component)(result & 3);
        var inside = (Component)((result >> 2) & 15);
        var name = (outside, inside, (result & 64) != 0) switch
        {
            (Component.Block, Component.Flow, true) => "list-item",
            (Component.Inline, Component.Flow, true) => "inline list-item",
            (Component.RunIn, Component.Flow, true) => "run-in list-item",
            (Component.Block, Component.FlowRoot, true) => "flow-root list-item",
            (Component.Inline, Component.FlowRoot, true) => "inline flow-root list-item",
            (Component.RunIn, Component.FlowRoot, true) => "run-in flow-root list-item",
            (Component.Block, Component.Flow, false) => "block",
            (Component.Inline, Component.Flow, false) => "inline",
            (Component.RunIn, Component.Flow, false) => "run-in",
            (Component.Block, Component.FlowRoot, false) => "flow-root",
            (Component.Inline, Component.FlowRoot, false) => "inline-block",
            (Component.RunIn, Component.FlowRoot, false) => "run-in flow-root",
            (Component.Block, Component.Table, false) => "table",
            (Component.Inline, Component.Table, false) => "inline-table",
            (Component.RunIn, Component.Table, false) => "run-in table",
            (Component.Block, Component.Flex, false) => "flex",
            (Component.Inline, Component.Flex, false) => "inline-flex",
            (Component.RunIn, Component.Flex, false) => "run-in flex",
            (Component.Block, Component.Grid, false) => "grid",
            (Component.Inline, Component.Grid, false) => "inline-grid",
            (Component.RunIn, Component.Grid, false) => "run-in grid",
            (Component.Block, Component.GridLanes, false) => "grid-lanes",
            (Component.Inline, Component.GridLanes, false) => "inline-grid-lanes",
            (Component.RunIn, Component.GridLanes, false) => "run-in grid-lanes",
            (Component.Block, Component.Ruby, false) => "block ruby",
            (Component.Inline, Component.Ruby, false) => "ruby",
            (Component.RunIn, Component.Ruby, false) => "run-in ruby",
            _ => null,
        };
        return name is null ? null : new CssKeyword(name);
    }

    private static int Classify(ReadOnlySpan<byte> parts)
    {
        var outside = Component.Missing;
        var inside = Component.Missing;
        var marker = false;
        foreach (var part in parts)
        {
            switch ((Component)part)
            {
                case >= Component.Block and <= Component.RunIn when outside == Component.Missing:
                    outside = (Component)part;
                    break;
                case >= Component.Flow and <= Component.Ruby when inside == Component.Missing:
                    inside = (Component)part;
                    break;
                case Component.ListItem when !marker:
                    marker = true;
                    break;
                default:
                    return -1;
            }
        }
        if (marker && inside > Component.FlowRoot)
        {
            return -1;
        }
        if (inside == Component.Missing)
        {
            inside = Component.Flow;
        }
        if (outside == Component.Missing)
        {
            outside = inside == Component.Ruby ? Component.Inline : Component.Block;
        }
        return (int)outside | ((int)inside << 2) | (marker ? 64 : 0);
    }

    public static bool IsListItem(string display)
        => display is "list-item" or "flow-root list-item" || IsInlineListItem(display) || IsInlineListRoot(display);

    internal static bool IsListItem(CssValue display)
        => display is CssKeyword keyword && IsListItem(keyword.Name);

    public static bool IsInlineListItem(string display)
        => display is "inline list-item" or "run-in list-item";

    internal static bool IsInlineListItem(CssValue? display)
        => display is CssKeyword keyword && IsInlineListItem(keyword.Name);

    public static bool IsInlineListRoot(string? display)
        => display is "inline flow-root list-item" or "run-in flow-root list-item";
}
