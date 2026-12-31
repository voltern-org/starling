// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;

namespace Starling.Layout.Block;

/// <summary>CSS Align 3 §6.1.1. A non-normal self position selects
/// fit-content sizing before the auto margins absorb positive free space.</summary>
internal readonly record struct BlockJustification(string? Position, bool Safe = false, bool Last = false, bool LegacyText = false)
{
    [Flags]
    private enum Edges
    {
        None = 0,
        ParentStartHigh = 1,
        SelfStartHigh = 2,
        Safe = 4,
        Last = 8,
        LineLeftHigh = 16,
    }

    public bool Active => Position is not null;
    public bool FitAuto => !LegacyText && Position is not (null or "stretch");

    public static string? LegacyTextPosition(string? value) => value switch
    {
        "-webkit-left" => "left",
        "-webkit-center" => "center",
        "-webkit-right" => "right",
        _ => null,
    };

    public static BlockJustification For(Box.Box child)
    {
        if (child is Box.AnonymousBlockBox || child.Style is not { } style)
        {
            return default;
        }

        var parent = child.Parent?.Style;
        var value = style.Get(PropertyId.JustifySelf);
        if (value is CssKeyword { Name: "auto" })
        {
            if (child.IsBlockInInline)
            {
                return default;
            }
            value = parent?.Get(PropertyId.JustifyItems);
        }
        if (value is CssKeyword { Name: "auto" or "normal" or "legacy" }
            && parent?.Get(PropertyId.TextAlignAll) is CssKeyword alignment
            && LegacyTextPosition(alignment.Name) is { } legacy)
        {
            return new(legacy, Safe: true, LegacyText: true);
        }
        return value switch
        {
            CssKeyword { Name: "auto" or "normal" or "legacy" } => default,
            CssKeyword { Name: "anchor-center" } => new("center"),
            CssKeyword position => new(position.Name),
            CssValueList { Values: [CssKeyword { Name: "legacy" }, CssKeyword position] } => new(position.Name),
            CssValueList { Values: [CssKeyword position, CssKeyword { Name: "legacy" }] } => new(position.Name),
            CssValueList { Values: [CssKeyword qualifier, CssKeyword position] }
                => new(position.Name, qualifier.Name == "safe", qualifier.Name == "last"),
            _ => default,
        };
    }

    public double Offset(Box.Box child, double available, double marginBox, bool vertical)
    {
        if (Position is null || available == marginBox || IntrinsicSizes.IsProbe(available))
        {
            return 0;
        }

        var parent = child.Parent?.Style;
        var parentSideways = parent?.Get(PropertyId.WritingMode) is CssKeyword { Name: "sideways-lr" };
        var parentHigh = (parent?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" }) ^ parentSideways;
        var mode = (child.Style?.Get(PropertyId.WritingMode) as CssKeyword)?.Name ?? "horizontal-tb";
        var selfHigh = vertical == (mode != "horizontal-tb")
            ? (child.Style?.Get(PropertyId.Direction) is CssKeyword { Name: "rtl" }) ^ (mode == "sideways-lr")
            : mode is "vertical-rl" or "sideways-rl";

#if STARLING_BLOOD_ENGINE
        var flags = (parentHigh ? Edges.ParentStartHigh : Edges.None)
            | (selfHigh ? Edges.SelfStartHigh : Edges.None)
            | (Safe ? Edges.Safe : Edges.None)
            | (Last ? Edges.Last : Edges.None)
            | (parentSideways ? Edges.LineLeftHigh : Edges.None);
        Span<double> sizes = [available, marginBox];
        if (Starling.Codecs.BloodNative.BlockJustification(Position, (int)flags, sizes) is { } valid)
        {
            return valid ? sizes[0] : 0;
        }
#endif
        var free = available - marginBox;
        if (!double.IsFinite(free))
        {
            return 0;
        }
        if (free < 0 && (Safe || Position is "stretch" or "baseline"))
        {
            return parentHigh ? free : 0;
        }
        return Position switch
        {
            "center" => free / 2,
            "start" or "flex-start" or "flow-start" => parentHigh ? free : 0,
            "end" or "flex-end" or "flow-end" => parentHigh ? 0 : free,
            "self-start" or "stretch" => selfHigh ? free : 0,
            "self-end" => selfHigh ? 0 : free,
            "left" => parentSideways ? free : 0,
            "right" => parentSideways ? 0 : free,
            "baseline" => selfHigh != Last ? free : 0,
            _ => 0,
        };
    }
}
