// SPDX-License-Identifier: Apache-2.0
using Starling.Css.Cascade;
using Starling.Css.Properties;
using Starling.Css.Values;
using Starling.Dom;

namespace Starling.Layout.Box;

/// <summary>CSS Images §§4.5–4.6. The image, embedded document viewport
/// and pointer input use the same fitted rectangle.</summary>
internal static class ReplacedContent
{
    internal static Rect Fit(ImageBox image, Rect box, ComputedStyle? style)
    {
        var fit = (style?.Get(PropertyId.ObjectFit) as CssKeyword)?.Name ?? "fill";
        var position = style?.Get(PropertyId.ObjectPosition);
        if (image.Natural != NaturalDimensions.None)
        {
            return Fit(box, image.IntrinsicWidth, image.IntrinsicHeight, image.Natural, fit, position);
        }

        // CSS Images 3 §4.3.1. The default object size for a missing
        // dimension is the content box, not the layout fallback size.
        var partial = image.Source?.Natural ?? (image.Element is { LocalName: "object" or "embed" } element
            ? HtmlEmbeddedImages.SvgDimensions(element) : null);
        return partial is { Ratio: null } value && (value.Width.HasValue || value.Height.HasValue)
            ? Fit(box, value.Width ?? box.Width, value.Height ?? box.Height, NaturalDimensions.None, fit, position)
            : box;
    }

    internal static Rect Fit(Rect box, double width, double height, NaturalDimensions natural, string fit, CssValue? position)
    {
        var mode = fit switch
        {
            "contain" => 1,
            "cover" => 2,
            "none" => 3,
            "scale-down" => 4,
            "cover scale-down" => 5,
            _ => 0,
        };
        if (width <= 0 || height <= 0 || box.Width <= 0 || box.Height <= 0)
        {
            return box;
        }

        // Computed coordinates are relative to the start edge. Non-linear
        // calculations need the actual (possibly negative) remaining space.
        var dx = LinearLengthPercentage.Percentage(50);
        var dy = dx;
        CssCalc? calcX = null, calcY = null;
        if (position is CssValueList { Values: [var x, var y] })
        {
            (dx, calcX) = Coordinate(x);
            (dy, calcY) = Coordinate(y);
        }

        // Fill leaves no remaining space for percentages. A length
        // component can still shift the object beyond the content box.
        if (mode == 0 && dx.Px == 0 && dy.Px == 0 && calcX is null && calcY is null)
        {
            return box;
        }
        Span<double> metrics = [box.X, box.Y, box.Width, box.Height, width, height,
            dx.Px, dx.Percent / 100, dy.Px, dy.Percent / 100];
        if (!Calculate(mode, natural, metrics))
        {
            return box;
        }
        if (calcX is not null)
        {
            metrics[0] = box.X + Offset(calcX, box.Width - metrics[2]);
        }
        if (calcY is not null)
        {
            metrics[1] = box.Y + Offset(calcY, box.Height - metrics[3]);
        }
        return new Rect(metrics[0], metrics[1], metrics[2], metrics[3]);
    }

    private static (LinearLengthPercentage Offset, CssCalc? Deferred) Coordinate(CssValue value) => value switch
    {
        CssCalc calc => (LinearLengthPercentage.Zero, calc),
        CssLength length => (LinearLengthPercentage.Length(Block.BlockLayout.ToPx(length)), null),
        CssNumber number => (LinearLengthPercentage.Length(number.Value), null),
        CssPercentage percentage => (LinearLengthPercentage.Percentage(percentage.Value), null),
        CssKeyword { Name: "left" or "top" } => (LinearLengthPercentage.Zero, null),
        CssKeyword { Name: "right" or "bottom" } => (LinearLengthPercentage.Percentage(100), null),
        _ => (LinearLengthPercentage.Percentage(50), null),
    };

    private static double Offset(CssCalc calc, double basis) =>
        CssCalcResolver.Resolve(calc, CssResolutionContext.Default with { PercentageBasisPx = basis }) is CssLength px
            && double.IsFinite(px.Value) ? px.Value : basis / 2;

    private static bool Calculate(int mode, NaturalDimensions natural, Span<double> metrics)
    {
#if STARLING_BLOOD_ENGINE
        var flags = natural switch { NaturalDimensions.RatioOnly => 8, NaturalDimensions.None => 32, _ => 0 };
        if (Starling.Codecs.BloodNative.ObjectFit(mode | flags, metrics) is { } valid)
        {
            return valid;
        }
#endif
        foreach (var metric in metrics)
        {
            if (!double.IsFinite(metric))
            {
                return false;
            }
        }
        var horizontal = metrics[2] / metrics[4];
        var vertical = metrics[3] / metrics[5];
        var scale = mode is 2 or 5 ? Math.Max(horizontal, vertical) : Math.Min(horizontal, vertical);
        if (natural == NaturalDimensions.Size && (mode == 3 || (mode is 4 or 5 && scale > 1)))
        {
            scale = 1;
        }

        var width = mode == 0 ? metrics[2] : metrics[4] * scale;
        var height = mode == 0 ? metrics[3] : metrics[5] * scale;
        if (natural == NaturalDimensions.None)
        {
            width = mode switch { 3 => metrics[4], 4 or 5 => Math.Min(metrics[2], metrics[4]), _ => metrics[2] };
            height = mode switch { 3 => metrics[5], 4 or 5 => Math.Min(metrics[3], metrics[5]), _ => metrics[3] };
        }
        var x = metrics[0] + (metrics[2] - width) * metrics[7] + metrics[6];
        var y = metrics[1] + (metrics[3] - height) * metrics[9] + metrics[8];
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0 || !double.IsFinite(x) || !double.IsFinite(y))
        {
            return false;
        }

        metrics[0] = x;
        metrics[1] = y;
        metrics[2] = width;
        metrics[3] = height;
        return true;
    }
}
