// SPDX-License-Identifier: Apache-2.0
using Starling.Css.FontLoading;
using Starling.Css.Properties;
using Starling.Css.Values;
using static Starling.Css.Values.CssNumericInterpolation;

namespace Starling.Css.Animations;

public static partial class Interpolator
{
    internal static CssValue FontEndpoint(PropertyId property, CssValue value, CssResolutionContext context, CssValue? parentWeight)
    {
        switch (property)
        {
            case PropertyId.FontWeight:
                var inherited = (parentWeight as CssNumber)?.Value ?? FontWeightValue.Normal;
                return FontWeightValue.Compute(value, inherited) is { } weight && (value as CssNumber)?.Value != weight
                    ? new CssNumber(weight)
                    : value;
            case PropertyId.FontStretch:
                return ComputedFontSelection.ComputeWidth(value);
            case PropertyId.FontSizeAdjust:
                if (value is CssKeyword { Name: "none" } || Adjustment(value).Amount is >= 0)
                {
                    return value;
                }

                return FontAdjustment.Compute(value, context.FontSizeForAdjustment, context.FontMetricsForAdjustment).Value;
            case PropertyId.FontFeatureSettings:
            case PropertyId.FontVariationSettings:
                return OpenTypeSettings.Compute(value, variation: property == PropertyId.FontVariationSettings);
            default:
                return value;
        }
    }

    // A null progress adds the two settings. A null result leaves the
    // caller to use discrete interpolation or replacement composition.
    private static CssValue? CombineFontSettings(PropertyId property, CssValue from, CssValue to, double? progress)
    {
        switch (property)
        {
            case PropertyId.FontStretch:
                return ComputedFontSelection.ComputeWidth(from) is CssPercentage a
                    && ComputedFontSelection.ComputeWidth(to) is CssPercentage b
                    ? new CssPercentage(CombineAmount(a.Value, b.Value, progress))
                    : null;
            case PropertyId.FontSizeAdjust:
                var (metric, start) = Adjustment(from);
                var (other, end) = Adjustment(to);
                if (start is null || end is null || metric != other)
                {
                    return null;
                }

                var ratio = new CssNumber(CombineAmount(start.Value, end.Value, progress));
                return metric is null ? ratio : new CssValueList([metric, ratio]);
            case PropertyId.FontVariationSettings:
                return CombineAxes(from, to, progress);
            default:
                return null;
        }
    }

    private static (CssKeyword? Metric, double? Amount) Adjustment(CssValue value) => value switch
    {
        CssNumber number => (null, number.Value),
        CssValueList { Values: [CssKeyword metric, CssNumber number] } => (metric.Name == "ex-height" ? null : metric, number.Value),
        _ => (null, null),
    };

    private static double CombineAmount(double from, double to, double? progress)
        => progress is { } p ? Blend(from, to, p, 0, double.PositiveInfinity) : from + to;

    // CSS Fonts 4 §8.2. Variation axes combine only when their sets of
    // case-sensitive OpenType tags match after computing the maps.
    private static CssValueList? CombineAxes(CssValue from, CssValue to, double? progress)
    {
        if (OpenTypeSettings.Compute(from, variation: true) is not CssValueList { Values: var a }
            || OpenTypeSettings.Compute(to, variation: true) is not CssValueList { Values: var b }
            || a.Count != b.Count || a.Count % 3 != 2)
        {
            return null;
        }

        var result = new CssValue[a.Count];
        for (var i = 0; i < a.Count; i += 3)
        {
            if (a[i] is not CssString tag || tag != b[i] || a[i + 1] is not CssNumber start || b[i + 1] is not CssNumber end)
            {
                return null;
            }

            if (i > 0)
            {
                result[i - 1] = a[i - 1];
            }

            result[i] = tag;
            result[i + 1] = new CssNumber(progress is { } p
                ? Blend(start.Value, end.Value, p, -OpenTypeSettings.AxisLimit, OpenTypeSettings.AxisLimit)
                : OpenTypeSettings.Coordinate(start.Value + end.Value));
        }

        return new CssValueList(result);
    }
}
