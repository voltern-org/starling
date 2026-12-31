// SPDX-License-Identifier: Apache-2.0
namespace Starling.Css.Values;

internal static class FontAdjustment
{
    // A calculated weight or stretch enters the face matcher before the
    // other properties resolve their font-relative lengths.
    internal static double ClampSelection(double value, bool weight)
    {
#if STARLING_BLOOD_ENGINE
        Span<double> values = [value];
        if (Starling.Codecs.BloodNative.TryCssFontAdjust(values, weight ? 1 : 2))
        {
            return values[0];
        }
#endif
        if (double.IsNaN(value))
        {
            value = 0;
        }
        if (!weight)
        {
            return Math.Max(0, value);
        }

        value = Math.Clamp(value, 1, 1000);
        var rounded = Math.Floor(value * 1e9 + 0.5) / 1e9;
        return Math.Abs(rounded - value) <= value * 2.220446049250313e-16 ? rounded : value;
    }

    internal static (CssValue Value, double Scale) Compute(CssValue value, double size, FontMetrics metrics)
    {
        var amount = value;
        CssKeyword? metric = null;
        if (value is CssValueList { Values: [CssKeyword key, var number] })
        {
            metric = key;
            amount = number;
        }

        if (amount is not (CssNumber or CssKeyword { Name: "from-font" }))
        {
            return (new CssKeyword("none"), 1);
        }
        var requested = amount is CssNumber ratio ? double.IsFinite(ratio.Value) ? ratio.Value : 0 : double.NaN;
        var measured = metric?.Name switch
        {
            "cap-height" => metrics.CapHeightPx,
            "ch-width" => metrics.ZeroAdvancePx,
            "ic-width" => metrics.IcAdvancePx,
            "ic-height" => metrics.IcHeightPx,
            _ => metrics.XHeightPx,
        };
        var (computed, scale) = Normalize(size, measured, requested);
        if (computed < 0)
        {
            return (new CssKeyword("none"), 1);
        }

        if (amount is CssNumber existing && existing.Value == computed)
        {
            return (value, scale);
        }

        var result = new CssNumber(computed);
        return (metric is null ? result : new CssValueList([metric, result]), scale);
    }

    // CSS Fonts 5 §3.4. A missing metric prevents adjustment. The
    // from-font keyword computes to none when no aspect value exists.
    private static (double Ratio, double Scale) Normalize(double size, double metric, double requested)
    {
#if STARLING_BLOOD_ENGINE
        Span<double> values = [size, metric, requested];
        if (Starling.Codecs.BloodNative.TryCssFontAdjust(values, 0))
        {
            return (values[0], values[1]);
        }
#endif
        var actual = size > 0 && metric > 0 ? metric / size : -1;
        var ratio = double.IsNaN(requested) ? actual : Math.Max(0, requested);
        var scale = actual > 0 ? ratio / actual : 1;
        return (double.IsFinite(ratio) ? ratio : -1, double.IsFinite(scale) ? scale : 1);
    }
}
