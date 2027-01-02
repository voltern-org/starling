// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Layout.Block;
using Starling.Layout.Box;

namespace Starling.Layout.Position;

internal sealed partial class PositionLayout
{
    private enum RatioSize
    {
        Specified,
        Fit,
        Normal,
        Stretch,
    }

    // CSS Position 3 §4.1. Explicit stretch can override a preferred ratio.
    // Normal stretch yields to a definite size on the other axis. When both
    // axes have the same automatic behavior, size the inline axis first.
    private Size? PreferredRatioSize(Box.Box box, PositionedProps props, Rect cb, AxisAlignment x, AxisAlignment y)
    {
        if (box.Style is not { } style || Table.TableLayout.IsTable(box))
        {
            return null;
        }
        double ratio;
        var authored = true;
        if (box is ImageBox image)
        {
            var contained = IntrinsicSizes.ContainedWidth(image).HasValue || IntrinsicSizes.ContainedHeight(image).HasValue;
            if (!IntrinsicSizes.TryGetReplacedRatio(image, contained, out ratio, out authored))
            {
                return null;
            }
        }
        else if (!IntrinsicSizes.TryGetPreferredRatio(style, out ratio))
        {
            return null;
        }

        var verticalText = ModeOf(style) is not WritingMode.HorizontalTb;
        var width = BlockLayout.ContentBoxSize(box,
            BlockLayout.ResolveLength(style, PropertyId.Width, cb.Width, _viewport, allowAuto: true), horizontal: true);
        var height = BlockLayout.ContentBoxSize(box,
            BlockLayout.ResolveLength(style, PropertyId.Height, cb.Height, _viewport, allowAuto: true), horizontal: false);
        // Intrinsic sizing keywords on the block axis behave as auto, so a
        // preferred ratio can supply the block size (css-sizing-3 §5.2).
        bool Automatic(CssValue? value, PropertyId property)
            => value is CssKeyword { Name: "auto" }
                || (property == (verticalText ? PropertyId.Width : PropertyId.Height)
                    && IntrinsicSizes.IsIntrinsicSizeKeyword(value));
        if ((width.HasValue && height.HasValue)
            || (width is null && !Automatic(style.Get(PropertyId.Width), PropertyId.Width))
            || (height is null && !Automatic(style.Get(PropertyId.Height), PropertyId.Height)))
        {
            return null;
        }

        var (left, right) = ResolveInsets(props.Left, props.Right, cb.Width, x.Reversed);
        var (top, bottom) = ResolveInsets(props.Top, props.Bottom, cb.Height, y.Reversed);
        var horizontal = box.Padding.Horizontal + box.Border.Horizontal;
        var vertical = box.Padding.Vertical + box.Border.Vertical;
        var availableWidth = Math.Max(0, cb.Width - (left ?? 0) - (right ?? 0) - box.Margin.Horizontal - horizontal);
        var availableHeight = Math.Max(0, cb.Height - (top ?? 0) - (bottom ?? 0) - box.Margin.Vertical - vertical);
        var xMode = Mode(width, left, right, x);
        var yMode = Mode(height, top, bottom, y);
        if (xMode is RatioSize.Fit && yMode is RatioSize.Fit)
        {
            if (box is ImageBox)
            {
                // The replaced-size algorithm already accounts for natural
                // dimensions, a specified ratio and min/max constraints.
                return null;
            }
            if (verticalText)
            {
                var (min, max) = _block.VerticalIntrinsicInlineSizes(box, availableWidth);
                height = Math.Min(max, Math.Max(min, availableHeight));
            }
            else
            {
                width = _block.FitContentWidth(box, availableWidth, cb.Width);
            }
        }

        var transfers = _block.TransferredHeightConstraints(box, cb.Height);
        var preferredWidth = _block.ClampWidth(box, width ?? 0, availableWidth, cb.Width,
            transferredMin: transfers.Min, transferredMax: transfers.Max, containerHeight: cb.Height);
        var preferredHeight = _block.ClampHeight(box, height ?? 0, cb.Height);
        var stretchWidth = _block.ClampWidth(box, availableWidth, availableWidth, cb.Width,
            transferredMin: transfers.Min, transferredMax: transfers.Max, containerHeight: cb.Height);
        var stretchHeight = _block.ClampHeight(box, availableHeight, cb.Height);
        var borderBox = authored && style.Get(PropertyId.BoxSizing) is CssKeyword { Name: "border-box" };
        double w, h;
#if STARLING_BLOOD_ENGINE
        Span<double> sizes = [preferredWidth, preferredHeight, stretchWidth, stretchHeight,
            ratio, borderBox ? horizontal : 0, borderBox ? vertical : 0];
        var flags = (int)xMode | ((int)yMode << 2) | (verticalText ? 16 : 0);
        if (Starling.Codecs.BloodNative.AbsoluteSize(flags, sizes) is { } valid)
        {
            if (!valid)
            {
                return null;
            }

            w = sizes[0];
            h = sizes[1];
        }
        else
#endif
        {
            w = xMode >= RatioSize.Normal ? stretchWidth : preferredWidth;
            h = yMode >= RatioSize.Normal ? stretchHeight : preferredHeight;
            var xFixed = xMode is RatioSize.Specified or RatioSize.Stretch;
            var yFixed = yMode is RatioSize.Specified or RatioSize.Stretch;
            if (!xFixed || !yFixed)
            {
                if (xFixed || (!yFixed && (xMode > yMode || (xMode == yMode && !verticalText))))
                {
                    h = borderBox ? IntrinsicSizes.RatioContentHeight(box, w, ratio) : w / ratio;
                }
                else
                {
                    w = borderBox ? IntrinsicSizes.RatioContentWidth(box, h, ratio) : h * ratio;
                }
            }
        }

        // css-sizing-4 §5.2: the automatic content-based minimum size in the
        // ratio-dependent axis is the min-content block size, capped by the
        // maximum block size. It does not apply to replaced elements or box
        // containers scrollable in that axis.
        var blockAxisAutomatic = style.Get(PropertyId.Height) is null
            or CssKeyword { Name: "auto" or "min-content" or "max-content" or "fit-content" };
        if (!verticalText && blockAxisAutomatic && box is not ImageBox
            && style.Get(PropertyId.MinHeight) is CssKeyword { Name: "auto" }
            && style.Get(PropertyId.OverflowY) is not CssKeyword { Name: "hidden" or "scroll" or "auto" })
        {
            var measured = _block.LayoutItem(box, Math.Max(0, w), null, subgrid: default, measure: true);
            if (BlockLayout.ContentBoxSize(box, BlockLayout.ResolveMaxLength(style, PropertyId.MaxHeight, cb.Height, _viewport), horizontal: false) is { } maxHeight)
            {
                measured = Math.Min(measured, maxHeight);
            }
            h = Math.Max(h, measured);
        }
        return double.IsFinite(w) && double.IsFinite(h) ? new Size(w, h) : null;

        static RatioSize Mode(double? size, double? low, double? high, AxisAlignment axis)
            => size.HasValue ? RatioSize.Specified
                : !axis.Stretch || !low.HasValue || !high.HasValue ? RatioSize.Fit
                : axis.Position == "stretch" ? RatioSize.Stretch : RatioSize.Normal;
    }
}
