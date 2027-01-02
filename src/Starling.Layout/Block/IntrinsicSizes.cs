using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Box;
using Starling.Layout.Inline;

namespace Starling.Layout.Block;

/// <summary>
/// Shared helpers for css-sizing-3 §4-5 intrinsic inline sizes and the
/// css-sizing-4 §5 preferred aspect ratio. The measurements themselves run
/// through <see cref="BlockLayout"/>'s measure-mode probes; this class owns
/// the pure pieces: reading the computed <c>aspect-ratio</c> value and walking
/// a probed subtree for its used content extent.
/// </summary>
internal static class IntrinsicSizes
{
    /// <summary>Probe width for max-content measurement — wide enough that
    /// nothing soft-wraps. Matches the inline-block shrink-to-fit and flex
    /// basis probes so cached extents agree across callers.</summary>
    internal const double ProbeWidth = 1_000_000d;

    /// <summary>
    /// True when <paramref name="containerWidth"/> is a max-content probe: the
    /// containing block has no definite inline size yet, so nothing may
    /// resolve against it or distribute it as free space.
    /// </summary>
    internal static bool IsProbe(double containerWidth) => containerWidth >= ProbeWidth;

    /// <summary>
    /// The basis for percentages that refer to a containing block of inline
    /// size <paramref name="containerWidth"/>. Null under a max-content probe,
    /// where such a percentage is cyclic (css-sizing-3 §5.2.1): preferred and
    /// max sizes then behave as their initial value, and min sizes, margins,
    /// padding and gaps as zero.
    /// </summary>
    internal static double? PercentageBasis(double containerWidth)
        => IsProbe(containerWidth) ? null : containerWidth;

    /// <summary>True for the content-based sizing keywords and fit-content().</summary>
    internal static bool IsIntrinsicSizeKeyword(CssValue? value)
        => value is CssKeyword { Name: "min-content" or "max-content" or "fit-content" }
            or CssFunctionValue { Name: "fit-content" }
            or CssCalcSize { SizingBasis: CssKeyword { Name: "min-content" or "max-content" or "fit-content" } };

    /// <summary>
    /// The preferred aspect ratio (width / height) of a non-replaced box: any
    /// valid <c>&lt;ratio&gt;</c> component applies whether or not <c>auto</c>
    /// accompanies it (css-sizing-4 §5.1 — the <c>auto</c> branch only changes
    /// behaviour for replaced elements with a natural ratio).
    /// </summary>
    internal static bool TryGetPreferredRatio(ComputedStyle? style, out double ratio)
        => TryGetAspectRatio(style, out ratio, out _);

    // A bare ratio overrides the natural ratio. With auto it is only
    // used if no natural ratio remains after size containment.
    internal static bool TryGetReplacedRatio(ImageBox image, bool contained, out double ratio, out bool fromStyle)
    {
        var natural = !contained && image.Natural != NaturalDimensions.None;
        var hasDimensions = image.IntrinsicWidth > 0 && image.IntrinsicHeight > 0;
        fromStyle = TryGetAspectRatio(image.Style, out ratio, out var auto)
            && (!auto || !natural || !hasDimensions);
        if (fromStyle)
        {
            return true;
        }

        ratio = contained ? 1 : (image.IntrinsicWidth > 0 ? image.IntrinsicWidth : 1)
            / (image.IntrinsicHeight > 0 ? image.IntrinsicHeight : 1);
        return natural;
    }

    /// <summary>
    /// The content height that <paramref name="ratio"/> transfers from
    /// <paramref name="contentWidth"/>. The ratio relates the box-sizing box
    /// (css-sizing-4 §5.1), so under <c>border-box</c> it relates the border
    /// boxes. <paramref name="box"/>'s padding and border must be resolved.
    /// </summary>
    internal static double RatioContentHeight(Box.Box box, double contentWidth, double ratio)
    {
        var borderBox = UsesBorderBox(box);
        var horizontal = box.Padding.Horizontal + box.Border.Horizontal;
        var vertical = box.Padding.Vertical + box.Border.Vertical;
#if STARLING_BLOOD_ENGINE
        Span<double> sizes = [contentWidth, ratio, horizontal, vertical];
        if (Starling.Codecs.BloodNative.TrySizingAspectTransfer(sizes, borderBox, fromWidth: true))
        {
            return sizes[0];
        }
#endif
        return borderBox
            ? Math.Max(0, ((contentWidth + horizontal) / ratio) - vertical)
            : contentWidth / ratio;
    }

    /// <summary>
    /// The content width that <paramref name="ratio"/> transfers from
    /// <paramref name="contentHeight"/>; the inverse of
    /// <see cref="RatioContentHeight"/>.
    /// </summary>
    internal static double RatioContentWidth(Box.Box box, double contentHeight, double ratio)
    {
        var borderBox = UsesBorderBox(box);
        var horizontal = box.Padding.Horizontal + box.Border.Horizontal;
        var vertical = box.Padding.Vertical + box.Border.Vertical;
#if STARLING_BLOOD_ENGINE
        Span<double> sizes = [contentHeight, ratio, horizontal, vertical];
        if (Starling.Codecs.BloodNative.TrySizingAspectTransfer(sizes, borderBox, fromWidth: false))
        {
            return sizes[0];
        }
#endif
        return borderBox
            ? Math.Max(0, ((contentHeight + vertical) * ratio) - horizontal)
            : contentHeight * ratio;
    }

    internal static bool UsesBorderBox(Box.Box box)
        => box.Style?.Get(PropertyId.BoxSizing) is CssKeyword { Name: "border-box" }
            && TryGetAspectRatio(box.Style, out _, out var hasAuto) && !hasAuto;

    /// <summary>
    /// Read the computed <c>aspect-ratio</c> (css-sizing-4 §5.1,
    /// <c>auto || &lt;ratio&gt;</c>). Returns true when a usable
    /// <c>&lt;ratio&gt;</c> component is present; <paramref name="hasAuto"/>
    /// reports an accompanying <c>auto</c> so replaced elements can prefer
    /// their natural ratio. Degenerate ratios (zero, infinite) behave as
    /// <c>auto</c> per spec and return false.
    /// </summary>
    internal static bool TryGetAspectRatio(ComputedStyle? style, out double ratio, out bool hasAuto)
    {
        ratio = 0;
        hasAuto = false;
        if (style is null)
        {
            return false;
        }

        switch (style.Get(PropertyId.AspectRatio))
        {
            case CssKeyword k:
                hasAuto = k.Name == "auto";
                return false;
            case CssNumber n:
                return Validate(n.Value, ref ratio);
            case CssValueList list:
                {
                    // `16 / 9` parses as [number, "/" keyword, number]; an
                    // accompanying `auto` adds a keyword entry on either side.
                    double? first = null;
                    double? second = null;
                    for (var i = 0; i < list.Values.Count; i++)
                    {
                        switch (list.Values[i])
                        {
                            case CssKeyword { Name: "auto" }:
                                hasAuto = true;
                                break;
                            case CssNumber num when first is null:
                                first = num.Value;
                                break;
                            case CssNumber num when second is null:
                                second = num.Value;
                                break;
                        }
                    }
                    if (first is not { } w)
                    {
                        return false;
                    }

                    return Validate(second is { } h ? w / h : w, ref ratio);
                }
            default:
                return false;
        }

        static bool Validate(double candidate, ref double ratio)
        {
            if (!(candidate > 0) || !double.IsFinite(candidate))
            {
                return false;
            }

            ratio = candidate;
            return true;
        }
    }

    /// <summary>
    /// True when <paramref name="box"/> can take size containment: it is an
    /// element's principal box that is not a non-atomic inline, a table, an
    /// internal table box or a ruby box (css-contain-2 §3.1, §3.2).
    /// </summary>
    internal static bool ContainmentApplies(Box.Box box)
    {
        if (box.Kind is BoxKind.AnonymousBlock or BoxKind.Text || box.Element is null || box.Style is not { } style)
        {
            return false;
        }

        var display = style.Get(PropertyId.Display) is CssKeyword k ? k.Name : null;
        if (box.Kind == BoxKind.Inline && display is not ("inline-block" or "inline-flex" or "inline-grid" or "inline-grid-lanes")
            && !CssDisplay.IsInlineListRoot(display))
        {
            return false;
        }

        return display is null
            || !(display is "table" or "inline-table" || display.StartsWith("table-", StringComparison.Ordinal) || display.StartsWith("ruby", StringComparison.Ordinal));
    }

    /// <summary>
    /// The content-box width <paramref name="box"/> takes as if it had no
    /// content when it has size or inline-size containment
    /// (css-contain-2 §3.1, §3.2): its <c>contain-intrinsic-width</c>, or 0.
    /// Null when the physical width is not contained.
    /// </summary>
    internal static double? ContainedWidth(Box.Box box)
    {
        if (!Contained(box, inlineOnly: !VerticalInlineAxis(box)))
        {
            return null;
        }

        if (IntrinsicSizeOverride(box, PropertyId.ContainIntrinsicWidth) is { } width)
        {
            return width;
        }

        // Without an override, an empty multicol still has columns and gaps.
        var style = box.Style!;
        if (!VerticalInlineAxis(box) && (style.Get(PropertyId.ColumnCount) is CssNumber || style.Get(PropertyId.ColumnWidth) is CssLength))
        {
            var count = style.Get(PropertyId.ColumnCount) is CssNumber columns ? columns.Value : 1;
            var column = BlockLayout.ResolveLength(style, PropertyId.ColumnWidth, null, allowAuto: true) ?? 0;
            var gap = BlockLayout.ResolveLength(style, PropertyId.ColumnGap, 0) ?? BlockLayout.ResolveLength(style, PropertyId.FontSize, null) ?? 16;
            return column * count + gap * (count - 1);
        }

        return 0;
    }

    internal static bool VerticalInlineAxis(Box.Box box)
        => box.Style?.Get(PropertyId.WritingMode) is CssKeyword { Name: "vertical-lr" or "vertical-rl" or "sideways-lr" or "sideways-rl" };

    /// <summary>
    /// The content-box height an auto-height <paramref name="box"/> takes as if
    /// it had no content when it has size containment in the physical height
    /// (css-contain-2 §3.1): its <c>contain-intrinsic-height</c>, or 0. Null
    /// when the block axis is not contained, and for a grid container without
    /// <c>contain-intrinsic-height</c>, whose explicit tracks size it as if
    /// empty (see <see cref="SizedAsEmpty"/>). Without an override, a list
    /// box <c>select</c> is as tall as its rows.
    /// </summary>
    internal static double? ContainedHeight(Box.Box box)
    {
        if (!Contained(box, inlineOnly: VerticalInlineAxis(box)))
        {
            return ListBoxHeight(box);
        }

        if (IntrinsicSizeOverride(box, PropertyId.ContainIntrinsicHeight) is { } height)
        {
            return height;
        }

        return ListBoxHeight(box) ?? (box is not ImageBox && BlockLayout.IsGridContainer(box.Style) ? null : 0d);
    }

    /// <summary>[Spec] HTML §15.5.15: a list box is as tall as its display size in rows. As in Chrome, a row
    /// is as tall as the first option's border box, or 1.2 font sizes without options. Null for other
    /// boxes.</summary>
    internal static double? ListBoxHeight(Box.Box box)
    {
        if (box.Element is not { LocalName: "select", Namespace: Starling.Dom.Element.HtmlNamespace } select
            || box.GeneratedFor is not null || !Starling.Dom.HtmlFormControls.IsListBox(select))
        {
            return null;
        }

        var row = FirstOptionBox(box) is { Frame.Height: > 0 } option
            ? option.Frame.Height
            : 1.2 * (box.Style?.Get(PropertyId.FontSize) is CssLength size ? size.Value : 16);
        return Starling.Dom.HtmlFormControls.DisplaySize(select) * row;
    }

    private static Box.Box? FirstOptionBox(Box.Box parent)
    {
        foreach (var child in parent.Children)
        {
            if (child.Element is { LocalName: "option" } && child.GeneratedFor is null)
            {
                return child;
            }

            if (child.Element is { LocalName: "optgroup" } && FirstOptionBox(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    /// <summary>True when <paramref name="box"/> has layout containment
    /// (<c>contain: layout | content | strict</c> or <c>content-visibility:
    /// auto | hidden</c>), so it has no baseline for alignment
    /// (css-contain-2 §3.3, §4).</summary>
    internal static bool HasLayoutContainment(Box.Box box)
        => box.Style is { } style && box.HasLayoutContainment(style);

    /// <summary>True when <paramref name="box"/> has size containment in both
    /// axes, so its block size is computed as if it had no content.</summary>
    internal static bool SizedAsEmpty(Box.Box box) => Contained(box, inlineOnly: false);

    private static double? IntrinsicSizeOverride(Box.Box box, PropertyId property)
    {
        var value = box.Style!.Get(property);
        if (value is CssValueList { Values: [CssKeyword { Name: "auto" }, var fallback] })
        {
            if (IntrinsicSizeObserver.Read(box, horizontal: property == PropertyId.ContainIntrinsicWidth) is { } remembered)
            {
                return remembered;
            }
            value = fallback;
        }

        return value switch
        {
            CssLength length => Math.Max(0, BlockLayout.ToPx(length)),
            CssNumber { Value: 0 } => 0,
            _ => null,
        };
    }

    // container-type: size and contain: size|strict contain both axes;
    // container-type: inline-size and contain: inline-size only the inline
    // axis (css-conditional-5 §5.1, css-contain-2 §2).
    private static bool Contained(Box.Box box, bool inlineOnly)
    {
        if (!ContainmentApplies(box))
        {
            return false;
        }

        var style = box.Style!;
        return box.SkipsContents(style)
            || Has(style.Get(PropertyId.ContainerType), inlineOnly ? "inline-size" : null, null)
            || Has(style.Get(PropertyId.Contain), "strict", inlineOnly ? "inline-size" : null);

        static bool Has(CssValue? value, string? other, string? another)
        {
            if (value is CssValueList list)
            {
                foreach (var item in list.Values)
                {
                    if (Has(item, other, another))
                    {
                        return true;
                    }
                }

                return false;
            }

            return value is CssKeyword { Name: var name } && (name == "size" || name == other || name == another);
        }
    }

    /// <summary>
    /// Rightmost margin edge of the content inside <paramref name="box"/>
    /// after a measure-mode probe, in the box's content-box space. Only real
    /// content counts — text fragments, replaced boxes, atomic inlines, and
    /// fixed-width block children — because auto-width block frames are sized
    /// to the probe width and would report the probe width back as content.
    /// A flex container's content lives on its item frames (per-item
    /// main-axis offsets the text walk can't see), so it reads those
    /// directly. Out-of-flow boxes contribute nothing (CSS Sizing 3 §5). An
    /// inline-size-contained box reports its contained width instead.
    /// </summary>
    internal static double ContentExtent(Box.Box box, List<Box.Box>? children = null, bool maxContent = false)
        => ContentExtent(box, children, maxContent, layout: null);

    internal static double ContentExtent(Box.Box box, List<Box.Box>? children, bool maxContent, BlockLayout? layout)
        => ContainedWidth(box) ?? box.TextControlWidth ?? box.GridPositioningTracks?.IntrinsicWidth
            ?? Walk(box, inInline: false, maxContent, children, layout);

    // inInline: below a non-atomic inline box. Inline layout flattens a block
    // there into the surrounding line (block-in-inline) and never gives it a
    // frame, so its content is rooted at the formatting context like text.
    private static double? DefiniteBlockWidth(Box.Box box, PropertyId property)
    {
        if (box.Style?.Get(property) is CssFunctionValue { Name: "stretch" } stretch)
        {
            return BlockLayout.StretchInlineWidthBound(box, stretch, null, property == PropertyId.MinWidth ? 0 : null, null);
        }

        if (box.Style?.Get(property) is not (CssLength or CssNumber or CssPercentage or CssCalc))
        {
            return null;
        }

        // css-sizing-3 §5.2.1: a cyclic percentage in a max size property
        // behaves as its initial value (none) for a non-replaced box's
        // intrinsic contribution, while a minimum size resolves the
        // percentage against zero.
        if (property == PropertyId.MaxWidth && ContainsPercentage(box.Style.Get(property)))
        {
            return null;
        }

        var value = BlockLayout.ResolveLength(box.Style, property,
            percentageBasis: property == PropertyId.MinWidth ? 0 : null, viewport: null);
        if (value is null)
        {
            return null;
        }

        if (box.Style.Get(PropertyId.BoxSizing) is CssKeyword { Name: "border-box" })
        {
            value -= box.Padding.Horizontal + box.Border.Horizontal;
        }

        return Math.Max(0, value.Value);
    }

    private static double Walk(Box.Box box, bool inInline, bool maxContent, List<Box.Box>? children = null, BlockLayout? layout = null)
    {
        // Text fragments carry coordinates rooted at their inline formatting
        // context (the nearest block container), so descending into a block
        // child must add that child's content origin (frame X + left border +
        // left padding) and, on the way out, its right edges — otherwise a
        // padded descendant under-reports (Chromium counts the padding and
        // margins in max-content). Auto-width block FRAMES stay excluded:
        // they are sized to the probe width and would report it back.
        double max = 0;
        var floats = new BlockLayout.MaxContentFloatRun();
        var flex = !inInline && box.Kind != BoxKind.AnonymousBlock && BlockLayout.IsFlexContainer(box.Style);
        foreach (var child in children ?? box.Children)
        {
            if (child is not TextBox && BlockLayout.IsOutOfFlow(child.Style))
            {
                continue;
            }

            if (maxContent && !flex && !inInline && BlockLayout.IsFloat(child.Style))
            {
                max = Math.Max(max, floats.Add(child.Style, child.Frame.Width + child.Margin.Horizontal));
            }
            else
            {
                floats = default;
            }

            switch (child)
            {
                case { } item when flex:
                    max = Math.Max(max, item.Frame.X + item.Frame.Width + item.Margin.Right);
                    break;
                case TextBox tb:
                    var mode = WhiteSpaceMode.Resolve(tb.Style);
                    // Max-content has no soft wraps. Preserved spaces at
                    // those forced line ends hang only when they do not fit.
                    var canHang = mode.CollapseSpaces || (!maxContent && mode.Wrap && !mode.BreakSpaces);
                    foreach (var frag in tb.Fragments)
                    {
                        // The next glyph's position accounts for any spaces
                        // before it. Only spaces that cannot hang extend an
                        // intrinsic width at the end of the line.
                        if (canHang && IsHangingSpace(frag.Text))
                        {
                            continue;
                        }

                        var edge = frag.X + TextAdvance(frag.Width - frag.HangingEnd);
                        // A split run also accumulates the preceding glyph advances.
                        max = Math.Max(max, tb.Fragments.Count == 1 ? edge : TextAdvance(edge));
                    }
                    break;
                case ImageBox img:
                    max = Math.Max(max, img.Frame.X + img.Frame.Width + img.Margin.Right);
                    break;
                case InlineBox ib when
                    ib.Style?.Get(PropertyId.Display) is CssKeyword atomicDisplay
                    && (atomicDisplay.Name is "inline-block" or "inline-flex" or "inline-grid" or "inline-grid-lanes"
                        || CssDisplay.IsInlineListRoot(atomicDisplay.Name)):
                    max = Math.Max(max, ib.Frame.X + ib.Frame.Width + ib.Margin.Right);
                    break;
                case BlockBox bb when BlockLayout.IsFloat(bb.Style):
                    // A float is sized to fit its content, so its frame is
                    // content extent under any probe.
                    max = Math.Max(max, bb.Frame.X + bb.Frame.Width + bb.Margin.Right);
                    break;
                case BlockBox bb when !inInline && Table.TableLayout.IsTable(bb):
                    // A table is never wider than its max-content width, so
                    // its frame under a probe is real content extent.
                    max = Math.Max(max, bb.Frame.X + bb.Frame.Width + bb.Margin.Right);
                    break;
                case BlockBox bb when !inInline && bb.Style?.Get(PropertyId.Width) is CssLength or CssNumber { Value: 0 }
                    or CssCalcSize { SizingBasis: not CssKeyword { Name: "auto" or "stretch" } }
                    or CssFunctionValue { Name: "stretch", Arguments: [CssLength or CssNumber] }:
                    max = Math.Max(max, bb.Frame.X + bb.Frame.Width + bb.Margin.Right);
                    break;
                case BlockBox bb when !inInline:
                    var maxWidthLimit = DefiniteBlockWidth(bb, PropertyId.MaxWidth);
                    // A block box narrowed by its own max-width wraps its text
                    // under the probe; re-probe its content at the max-content
                    // width and apply the constraint to that content size.
                    var contribution = maxContent && layout is not null && maxWidthLimit is not null
                            && bb.Style is not null && bb.Kind != BoxKind.AnonymousBlock
                        ? layout.MaxContentWidth(bb, ProbeWidth)
                        : ContentExtent(bb, null, maxContent, layout);
                    if (bb.InlineSizeIsContentBased)
                    {
                        contribution = Math.Max(0, bb.Frame.Width - bb.Border.Horizontal - bb.Padding.Horizontal);
                    }
                    if (bb.Style?.Get(PropertyId.Width) is CssCalcSize size)
                    {
                        // An auto width under a probe is the probe itself. Only
                        // the measured content can supply the size keyword.
                        contribution = BlockLayout.ApplySize(bb, size, contribution, null, horizontal: true);
                    }

                    if (bb.IntrinsicTransferredMinWidth is { } transferredMinWidth)
                    {
                        contribution = Math.Max(contribution, transferredMinWidth);
                    }

                    if (maxWidthLimit is { } maxWidthCap)
                    {
                        contribution = Math.Min(contribution, maxWidthCap);
                        if (layout is not null && bb.Style?.Get(PropertyId.MinWidth) is CssKeyword { Name: "min-content" or "max-content" } keyword)
                        {
                            var floor = keyword.Name == "min-content" ? layout.MinContentWidth(bb) : layout.MaxContentWidth(bb, ProbeWidth);
                            contribution = Math.Max(contribution, floor);
                        }
                    }

                    if (DefiniteBlockWidth(bb, PropertyId.MinWidth) is { } minWidthFloor)
                    {
                        contribution = Math.Max(contribution, minWidthFloor);
                    }

                    if (bb.Style?.Get(PropertyId.MinWidth) is CssCalcSize { SizingBasis: CssKeyword { Name: "auto" } } minimum)
                    {
                        var ratio = bb.Style.Get(PropertyId.Height) is CssLength && TryGetPreferredRatio(bb.Style, out _);
                        var floor = BlockLayout.ApplySize(bb, minimum, ratio ? contribution : 0, null, horizontal: true);
                        contribution = ratio ? Math.Max(floor, bb.Frame.Width - bb.Border.Horizontal - bb.Padding.Horizontal)
                            : Math.Max(floor, contribution);
                    }

                    max = Math.Max(
                        max,
                        bb.Frame.X + bb.Border.Left + bb.Padding.Left
                            + contribution
                            + bb.Padding.Right + bb.Border.Right + bb.Margin.Right);
                    break;
                default:
                    // Non-atomic inline boxes: their text fragments are
                    // already rooted at this formatting context's origin.
                    max = Math.Max(max, Walk(child, inInline: true, maxContent, layout: layout));

                    // End padding and border follow the last fragment. A box
                    // without them ends at its last ink, as a trailing space
                    // is not content.
                    if (child is InlineBox { Metrics: { } metrics } inline
                        && metrics.Padding.Right + metrics.Border.Right > 0)
                    {
                        max = Math.Max(max, inline.EndEdgeX);
                    }

                    break;
            }
        }
        return max;
    }

    // A shaped advance can land one single-precision step away from
    // an integral length. Keep authored offsets and double-precision
    // measurements intact, and never adjust more than 1/1024 CSS px.
    private static double TextAdvance(double width)
    {
        var single = (float)width;
        if (single != width || float.IsInteger(single))
        {
            return width;
        }

        var whole = MathF.Round(single);
        if (whole == 0 || MathF.Abs(whole - single) > 1f / 1024)
        {
            return width;
        }

        var neighbor = single < whole ? MathF.BitDecrement(whole) : MathF.BitIncrement(whole);
        return single == neighbor ? whole : width;
    }

    internal static bool ContainsPercentage(CssValue? value)
    {
        switch (value)
        {
            case CssPercentage:
                return true;
            case CssCalc calc:
                return ContainsPercentage(calc.Expression);
            case CssCalcSize size:
                return ContainsPercentage(size.Basis) || ContainsPercentage(size.Calculation);
            case CssValueList list:
                foreach (var item in list.Values)
                {
                    if (ContainsPercentage(item))
                    {
                        return true;
                    }
                }

                return false;
            case CssFunctionValue function:
                foreach (var argument in function.Arguments)
                {
                    if (ContainsPercentage(argument))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    private static bool ContainsPercentage(CalcNode node)
        => node switch
        {
            CalcPercentage => true,
            CalcBinary binary => ContainsPercentage(binary.Left) || ContainsPercentage(binary.Right),
            CalcNegate negate => ContainsPercentage(negate.Operand),
            CalcFunction function => ContainsPercentage(function.Arguments),
            _ => false,
        };

    private static bool ContainsPercentage(IReadOnlyList<CalcNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (ContainsPercentage(node))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHangingSpace(string text)
    {
        foreach (var c in text)
        {
            if (c is not (' ' or '\t') && !WhiteSpaceMode.IsOtherSpaceSeparator(c))
            {
                return false;
            }
        }

        return true;
    }
}
