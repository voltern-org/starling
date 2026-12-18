using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;

namespace Starling.Layout.Flex;

/// <summary>
/// Translates the relevant flex keywords + lengths off a
/// <see cref="ComputedStyle"/> into the strongly-typed records flex layout
/// consumes. Mirrors <see cref="BlockLayout"/>'s pattern of reading
/// computed-style values directly off the style record — there's no separate
/// "used-value" pass for flex properties since they don't take percentages
/// outside of <c>flex-basis</c> (which is resolved at layout time).
/// </summary>
internal static class FlexParser
{
    public static FlexContainerProps ParseContainer(ComputedStyle? style, double widthBasis, double heightBasis, Size? viewport)
    {
        var direction = Keyword(style, PropertyId.FlexDirection, "row");
        var row = direction is "row" or "row-reverse";
        var reverse = direction is "row-reverse" or "column-reverse";
        var writingMode = Keyword(style, PropertyId.WritingMode, "horizontal-tb");
        var horizontal = writingMode == "horizontal-tb";
        var inlineReversed = (Keyword(style, PropertyId.Direction, "ltr") == "rtl") ^ (writingMode == "sideways-lr");
        var blockReversed = writingMode is "vertical-rl" or "sideways-rl";

        var wrapping = style?.Get(PropertyId.FlexWrap);
        var wrap = wrapping switch
        {
            CssKeyword { Name: "wrap" or "balance" } => FlexWrap.Wrap,
            CssKeyword { Name: "wrap-reverse" } or CssValueList => FlexWrap.WrapReverse,
            _ => FlexWrap.NoWrap,
        };
        var balance = wrapping is CssKeyword { Name: "balance" } or CssValueList;

        var axes = new FlexAxes(
            MainIsHorizontal: row == horizontal,
            MainIsReversed: (row ? inlineReversed : blockReversed) ^ reverse,
            CrossIsReversed: (row ? blockReversed : inlineReversed) ^ (wrap == FlexWrap.WrapReverse));

        // Physical left/right use line-left/right on a vertical inline axis.
        // On the vertical block axis both fall back to logical start.
        var hasLeftEdge = axes.MainIsHorizontal || row;
        var leftAtEnd = axes.MainIsReversed ^ (!axes.MainIsHorizontal && writingMode == "sideways-lr");
        var logicalStart = reverse ? JustifyContent.FlexEnd : JustifyContent.FlexStart;
        var justify = Keyword(style, PropertyId.JustifyContent, "flex-start") switch
        {
            "flex-end" => JustifyContent.FlexEnd,
            "start" => logicalStart,
            "end" => reverse ? JustifyContent.FlexStart : JustifyContent.FlexEnd,
            "left" when hasLeftEdge => leftAtEnd ? JustifyContent.FlexEnd : JustifyContent.FlexStart,
            "right" when hasLeftEdge => leftAtEnd ? JustifyContent.FlexStart : JustifyContent.FlexEnd,
            "left" or "right" => logicalStart,
            "center" => JustifyContent.Center,
            "space-between" => JustifyContent.SpaceBetween,
            "space-around" => JustifyContent.SpaceAround,
            "space-evenly" => JustifyContent.SpaceEvenly,
            _ => JustifyContent.FlexStart,
        };

        // `align-items: normal` resolves to `stretch` in flex containers
        // (CSS Box Alignment §5.3).
        var align = MapAlignItems(style, PropertyId.AlignItems, Keyword(style, PropertyId.AlignItems, "stretch"));

        // `align-content: normal` behaves as `stretch` in flex containers
        // (CSS Box Alignment §6.2). Baseline content-distribution takes its
        // start/end fallback (CSS Box Alignment §9.3).
        var contentAlign = Keyword(style, PropertyId.AlignContent, "normal") switch
        {
            "flex-start" => AlignContent.FlexStart,
            "flex-end" => AlignContent.FlexEnd,
            "start" or "baseline" or "first baseline" => AlignContent.Start,
            "end" or "last baseline" => AlignContent.End,
            "center" => AlignContent.Center,
            "space-between" => AlignContent.SpaceBetween,
            "space-around" => AlignContent.SpaceAround,
            "space-evenly" => AlignContent.SpaceEvenly,
            _ => AlignContent.Stretch, // normal | stretch
        };

        // `gap`'s initial computed value is the `normal` keyword, which for
        // flex resolves to 0 (CSS Box Alignment §8.1).
        var rowGap = ResolveGap(style, PropertyId.RowGap, horizontal ? heightBasis : widthBasis, viewport);
        var columnGap = ResolveGap(style, PropertyId.ColumnGap, horizontal ? widthBasis : heightBasis, viewport);

        // CSS Align §4.3–4.4: distributed values fall back to safe alignment.
        // Logical start can be opposite flex-start on either reversed axis.
        var safeMain = IsSafe(style, PropertyId.JustifyContent)
            || justify is JustifyContent.SpaceAround or JustifyContent.SpaceBetween or JustifyContent.SpaceEvenly;
        var safeCross = IsSafe(style, PropertyId.AlignContent)
            || contentAlign is AlignContent.SpaceAround or AlignContent.SpaceBetween or AlignContent.SpaceEvenly;
        // CSSWG #11937: scroll containers align toward the scroll origin.
        var scrolling = style?.Get(PropertyId.OverflowX) is CssKeyword { Name: not ("visible" or "clip") }
            || style?.Get(PropertyId.OverflowY) is CssKeyword { Name: not ("visible" or "clip") };
        var mainStart = scrolling ? JustifyContent.FlexStart : logicalStart;
        var crossStart = scrolling ? AlignContent.FlexStart : AlignContent.Start;
        return new FlexContainerProps(axes, wrap, new(justify, safeMain ? mainStart : justify), align,
            new(contentAlign, safeCross ? crossStart : contentAlign),
            row ? columnGap : rowGap, row ? rowGap : columnGap)
        {
            BalanceLines = balance ? (int)Math.Clamp(NumberOr(style, PropertyId.FlexLineCount, 1), 1, int.MaxValue) : 0,
        };
    }

    public static FlexItemProps ParseItem(ComputedStyle? style)
    {
        var grow = NumberOrZero(style, PropertyId.FlexGrow);
        // CSS Flex §7.2: flex-shrink's initial value is 1.
        var shrink = NumberOr(style, PropertyId.FlexShrink, fallback: 1);
        var basis = ParseBasis(style);
        // `order` may be negative (CSS Flexbox §5.4).
        var order = style?.Get(PropertyId.Order) is CssNumber orderNumber ? (int)Math.Round(orderNumber.Value) : 0;
        // `align-self: auto` (the initial) defers to the container's
        // align-items at layout time (CSS Flexbox §8.3).
        var self = Keyword(style, PropertyId.AlignSelf, "auto");
        FlexAlignment<AlignItems>? alignSelf = self == "auto" ? null : MapAlignItems(style, PropertyId.AlignSelf, self);
        return new FlexItemProps(grow, Math.Max(0, shrink), basis, order, alignSelf);
    }

    /// <summary>Map an align-items/align-self keyword to its enum value;
    /// <c>normal</c>, <c>stretch</c>, and anything unrecognised land on
    /// stretch (CSS Box Alignment §5.3).</summary>
    private static FlexAlignment<AlignItems> MapAlignItems(ComputedStyle? style, PropertyId id, string keyword)
    {
        var align = keyword switch
        {
            "flex-start" => AlignItems.FlexStart,
            "flex-end" => AlignItems.FlexEnd,
            "start" or "self-start" => AlignItems.Start,
            "end" or "self-end" => AlignItems.End,
            "center" => AlignItems.Center,
            "baseline" or "first baseline" => AlignItems.Baseline,
            "last baseline" => AlignItems.LastBaseline,
            _ => AlignItems.Stretch,
        };
        return new(align, IsSafe(style, id) ? AlignItems.Start : align);
    }

    private static bool IsSafe(ComputedStyle? style, PropertyId id)
        => style?.Get(id) is CssValueList { Values: [CssKeyword { Name: "safe" }, _] };

    /// <summary>
    /// Resolve a child's <c>flex-basis</c> to a fixed pixel length, or
    /// <c>null</c> to mean "fall back to the child's main-size property,
    /// then to its content size" (CSS Flex §9.2 step 3).
    /// </summary>
    private static double? ParseBasis(ComputedStyle? style)
    {
        if (style is null)
        {
            return null;
        }

        var value = style.Get(PropertyId.FlexBasis);
        return value switch
        {
            CssKeyword { Name: "auto" } => null,
            CssKeyword { Name: "content" } => null,
            CssLength len => BlockLayout.ToPx(len),
            CssNumber n => n.Value,
            // Percentages and calc() need the container's main size, so
            // FlexLayout.ResolveBasis resolves them at layout time.
            _ => null,
        };
    }

    private static double ResolveGap(ComputedStyle? style, PropertyId id, double basis, Size? viewport)
    {
        if (style is null)
        {
            return 0;
        }

        var value = style.Get(id);
        return value switch
        {
            CssKeyword { Name: "normal" } => 0,
            CssLength len => BlockLayout.ToPx(len, viewport),
            CssPercentage pct => basis * pct.Value / 100d,
            CssNumber n => n.Value,
            _ => 0,
        };
    }

    private static string Keyword(ComputedStyle? style, PropertyId id, string fallback)
    {
        return style?.Get(id) switch
        {
            CssKeyword k => k.Name.ToLowerInvariant(),
            CssValueList { Values: [CssKeyword { Name: "safe" or "unsafe" }, CssKeyword value] } => value.Name,
            CssValueList { Values: [CssKeyword { Name: "first" }, CssKeyword { Name: "baseline" }] } => "first baseline",
            CssValueList { Values: [CssKeyword { Name: "last" }, CssKeyword { Name: "baseline" }] } => "last baseline",
            _ => fallback,
        };
    }

    private static double NumberOrZero(ComputedStyle? style, PropertyId id)
        => NumberOr(style, id, 0);

    private static double NumberOr(ComputedStyle? style, PropertyId id, double fallback)
    {
        if (style is null)
        {
            return fallback;
        }

        return style.Get(id) switch
        {
            CssNumber n => Math.Max(0, n.Value),
            _ => fallback,
        };
    }
}
