// SPDX-License-Identifier: Apache-2.0
namespace Starling.Dom;

/// <summary>HTML §4.10.13–14. A missing progress value has position -1.</summary>
internal readonly record struct HtmlGauge(
    double Minimum, double Maximum, double Value, double Low, double High, double Optimum, double Position, int Region)
{
    internal static HtmlGauge Meter(Element meter)
        => Resolve(0, Attribute(meter, "min"), Attribute(meter, "max"), Attribute(meter, "value"),
            Attribute(meter, "low"), Attribute(meter, "high"), Attribute(meter, "optimum"));

    internal static HtmlGauge Progress(Element progress)
        => Resolve(progress.HasAttribute("value") ? 1 : 2, 0, Attribute(progress, "max"), Attribute(progress, "value"),
            double.NaN, double.NaN, double.NaN);

    private static double Attribute(Element element, string name)
        => ReflectedAttributes.ParseFloat(element.GetAttributeNS(null, name)) ?? double.NaN;

    private static HtmlGauge Resolve(int mode, double min, double max, double value, double low, double high, double optimum)
    {
#if STARLING_BLOOD_ENGINE
        Span<double> v = stackalloc double[] { min, max, value, low, high, optimum, 0, 0 };
        if (Starling.Codecs.BloodNative.TryHtmlGauge(v, mode))
        {
            return new(v[0], v[1], v[2], v[3], v[4], v[5], v[6], (int)v[7]);
        }
#endif
        min = double.IsNaN(min) ? 0 : min;
        max = double.IsNaN(max) || (mode != 0 && max <= 0) ? 1 : max;
        max = Math.Max(max, min);
        value = Math.Clamp(double.IsNaN(value) ? 0 : value, min, max);
        low = double.IsNaN(low) ? min : Math.Clamp(low, min, max);
        high = double.IsNaN(high) ? max : Math.Clamp(high, low, max);
        optimum = double.IsNaN(optimum) ? HtmlInputTypes.Midpoint(min, max) : Math.Clamp(optimum, min, max);
        var region = optimum < low ? value <= low ? 0 : value <= high ? 1 : 2
            : optimum > high ? value >= high ? 0 : value >= low ? 1 : 2
            : value < low || value > high ? 1 : 0;
        var position = mode == 2 ? -1 : Fraction(value, min, max);
        return new(min, max, value, low, high, optimum, position, region);
    }

    internal static double Fraction(double value, double min, double max)
    {
        if (value <= min)
        {
            return 0;
        }
        if (value >= max)
        {
            return 1;
        }
        var span = max - min;
        return double.IsFinite(span)
            ? (value - min) / span
            : (value * 0.5 - min * 0.5) / (max * 0.5 - min * 0.5);
    }
}
