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

        var width = BlockLayout.ContentBoxSize(box,
            BlockLayout.ResolveLength(style, PropertyId.Width, cb.Width, _viewport, allowAuto: true), horizontal: true);
        var height = BlockLayout.ContentBoxSize(box,
            BlockLayout.ResolveLength(style, PropertyId.Height, cb.Height, _viewport, allowAuto: true), horizontal: false);
        if ((width.HasValue && height.HasValue)
            || (width is null && style.Get(PropertyId.Width) is not CssKeyword { Name: "auto" })
            || (height is null && style.Get(PropertyId.Height) is not CssKeyword { Name: "auto" }))
        {
            return null;
        }

        var (left, right) = (props.Left.Resolve(cb.Width), props.Right.Resolve(cb.Width));
        var (top, bottom) = (props.Top.Resolve(cb.Height), props.Bottom.Resolve(cb.Height));
        var horizontal = box.Padding.Horizontal + box.Border.Horizontal;
        var vertical = box.Padding.Vertical + box.Border.Vertical;
        var availableWidth = Math.Max(0, cb.Width - (left ?? 0) - (right ?? 0) - box.Margin.Horizontal - horizontal);
        var availableHeight = Math.Max(0, cb.Height - (top ?? 0) - (bottom ?? 0) - box.Margin.Vertical - vertical);
        var xMode = Mode(width, left, right, x);
        var yMode = Mode(height, top, bottom, y);
        var verticalText = ModeOf(style) is not WritingMode.HorizontalTb;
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

        var preferredWidth = _block.ClampWidth(box, width ?? 0, availableWidth, cb.Width);
        var preferredHeight = _block.ClampHeight(box, height ?? 0, cb.Height);
        var stretchWidth = _block.ClampWidth(box, availableWidth, availableWidth, cb.Width);
        var stretchHeight = _block.ClampHeight(box, availableHeight, cb.Height);
        var borderBox = authored && style.Get(PropertyId.BoxSizing) is CssKeyword { Name: "border-box" };
#if STARLING_BLOOD_ENGINE
        Span<double> sizes = [preferredWidth, preferredHeight, stretchWidth, stretchHeight,
            ratio, borderBox ? horizontal : 0, borderBox ? vertical : 0];
        var flags = (int)xMode | ((int)yMode << 2) | (verticalText ? 16 : 0);
        if (Starling.Codecs.BloodNative.AbsoluteSize(flags, sizes) is { } valid)
        {
            return valid ? new Size(sizes[0], sizes[1]) : null;
        }
#endif
        var w = xMode >= RatioSize.Normal ? stretchWidth : preferredWidth;
        var h = yMode >= RatioSize.Normal ? stretchHeight : preferredHeight;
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
        return double.IsFinite(w) && double.IsFinite(h) ? new Size(w, h) : null;

        static RatioSize Mode(double? size, double? low, double? high, AxisAlignment axis)
            => size.HasValue ? RatioSize.Specified
                : !axis.Stretch || !low.HasValue || !high.HasValue ? RatioSize.Fit
                : axis.Position == "stretch" ? RatioSize.Stretch : RatioSize.Normal;
    }
}
